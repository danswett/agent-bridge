using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Watch;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Where pushes go out: the host's relay connection now. Replaced on every reconnect.
public interface IPushSender
{
    string AccountId { get; }
    bool Connected { get; }
    Task<PushResult> PushAsync(string endpoint, byte[] body, int ttl, string urgency, string? topic);
}

public sealed class RelayPushSender(RelayClient relay) : IPushSender
{
    public string AccountId => relay.AccountId;
    public bool Connected => !relay.Completion.IsCompleted;
    public Task<PushResult> PushAsync(string endpoint, byte[] body, int ttl, string urgency, string? topic) =>
        relay.PushAsync(endpoint, body, ttl, urgency, topic);
}

// How one question notice went to one device (#2649): who, which question, and the push service's answer as
// "delivered", "gone", "not-allowed", "retrying" or "refused". Never the endpoint, keys or the notice's words.
public sealed record PushNoticeOutcome(string Device, string Session, string? Question, NoticeKind Kind, string Outcome);

// Who asked to be notified: the channel's peer, the account its relay connection is signed
// in to, whether that relay lists the peer among the account's devices, and whether it lists
// it under a person's device kind (the same kinds RemoteAuthorization trusts with pins off).
public sealed record PushPeer(string Device, string Name, string AccountId, bool InAccount, byte[]? PublicKey = null, bool IsPerson = false)
{
    public static PushPeer Of(SecureChannel ch) =>
        new(ch.PeerId, ch.PeerName, ch.Relay.AccountId, ch.Relay.Presence.Any(p => p.Id == ch.PeerId), ch.PeerStatic,
            ch.Relay.Presence.Any(p => p.Id == ch.PeerId && RemoteAuthorization.RelayPersonKinds.Contains(p.Kind)));
}

public sealed record PushOptions
{
    // How long a question must stay pending before it is notified, and how long a session
    // must stay idle after a turn: one answered at the machine, or a turn that carries on
    // at once (the person is there), is not worth a phone buzzing.
    public TimeSpan QuestionDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan FinishedDelay { get; init; } = TimeSpan.FromSeconds(3);
    // Under the relay's 30 a minute per account, which every host of the account shares.
    // Past it, notices wait (only the latest per session and device is kept) rather than
    // being refused by the relay.
    public int MaxPerMinute { get; init; } = 20;
    // A push service that is briefly unavailable (429, 5xx) or a relay that is rate-limiting
    // is retried with backoff from RetryDelay, this many times in all.
    public int MaxAttempts { get; init; } = 5;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan QuestionTtl { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan FinishedTtl { get; init; } = TimeSpan.FromHours(6);
    // One finished notice per session and device in this long; a later one waits for its end, only
    // the latest kept, and goes only if the session is still idle then. 88% of pushes were
    // finished, ~9 an hour from one host, each waking a phone (#610).
    public TimeSpan FinishedCollapse { get; init; } = TimeSpan.FromMinutes(10);
    // A sign-in notice (#800) goes as soon as a session needs sign-in, and again this often while
    // any of that machine's sessions for the agent and account still does; never once per session.
    public TimeSpan SignInRepeat { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan SignInTtl { get; init; } = TimeSpan.FromHours(6);
    // A launched agent waiting on a folder-trust answer this long is told to the owner by the host, once per launch (owner decision B1).
    // Documented, no setting yet.
    public TimeSpan TrustWaitAfter { get; init; } = TimeSpan.FromMinutes(2);
    // #913 rule 5: a question still unanswered this long after its session's first question notice of
    // the episode alerts once more. Zero sends none.
    public TimeSpan ReminderAfter { get; init; } = TimeSpan.FromMinutes(15);
    // #913 rule 3: questions of other sessions notified this soon after one that went on its own join
    // one grouped notice instead of going one by one. Zero groups nothing.
    public TimeSpan BurstWindow { get; init; } = TimeSpan.FromSeconds(30);
    // S2b: delivery failures of the machine's lane are counted for this long from the first, and go as one count at the
    // window's end to devices that asked for them. A debounce, trailing: the next window opens with the next failure.
    public TimeSpan FailuresWindow { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan FailuresTtl { get; init; } = TimeSpan.FromHours(6);
    // #1190: a device is in use while it says it is on screen (sessions.focus) with input this recent.
    public TimeSpan ActiveFor { get; init; } = TimeSpan.FromMinutes(2);
}

// What one channel of a device last said it shows (sessions.focus, SessionService.Presences): on
// screen or not, the session open and the question whose card it shows, and when the person last
// gave input there, by the host's clock (null: unknown).
public sealed record DevicePresence(string Device, bool Visible, string? Open, string? OpenQuestion, DateTimeOffset? LastInput);

// Notifies the account's phones (Web Push, through the relay) when a session asks a
// question and when it finishes a turn, as agent-ha-bridge does through Home Assistant:
//
//   question  a session has a pending question it has not been notified for, still pending
//             after QuestionDelay. Once per question id, however often the session changes
//             (agent-ha-bridge's DaemonAnswerButtonSent): an answer typed in that briefly
//             still shows the question pending does not notify it again.
//   finished  a session went from working (or waiting) to idle with a response, and is still
//             idle after FinishedDelay. Nothing for an empty response, and once per finished
//             turn (agent-ha-bridge's agentStop / Stop hooks).
//   resolved  a question that was notified is no longer pending (answered anywhere, or the
//             session ended): its notification is replaced, as agent-ha-bridge clears it
//             (Clear-DaemonAnswerButtons), except on the device that answered it.
//   signIn    sessions of this machine need sign-in (#800 P0): one per agent and account, as soon
//             as the first does, then at most every SignInRepeat while any still does. A turn that
//             ended on a 401 is idle with the previous turn's answer, and nothing else told the
//             owner that every session on the machine had stopped.
//
//   group     #913 rule 3: two or more questions within BurstWindow. The first goes at once, as
//             itself, and opens the window; a question of another session made due while it is open
//             (and while the first, or one grouped, is still pending) goes into one notice of this
//             machine's, GroupKey's, made when the second arrives and changed in place, silently, as
//             more join or are answered. Once none of them is pending it is withdrawn, as a resolved.
//             Only questions: the Needs you list shows nothing else, so a sign-in is never grouped.
//   reminder  #913 rule 5: a question still pending ReminderAfter after its session's first question
//             notice of the episode (while the session is needsYou) goes once more, as itself with
//             data.reminder, to the devices that notice went to. Once per episode, never repeated;
//             lost with a restart of the host, which notifies the question again and counts anew.
//
// A finished turn is not notified to a device on screen now (Watching), which sees it, and is
// collapsed to one per session and device per FinishedCollapse, until the device answers or
// replies to that session again.
//
// While a person uses one of their devices (#1190: on screen, input in the last ActiveFor), a
// finished turn goes to none of them, and a question whose card that device shows goes to none
// either; any other question still goes. Checked as each notice goes, so a sessions.focus that
// arrives first wins, with no delay added to wait for one. A device that never said, or says no
// input time, is not in use: what it would have been sent goes as before.
//
// Every notice about a session shares one tag and topic, so a device shows only the
// latest one per session. Notices are kept per device and session until sent: a newer
// one replaces an older one still waiting, and one that failed because the relay
// connection dropped is sent on the next (spike S5 finding 5).
public sealed class PushNotifier : IAsyncDisposable, IManageNotices
{
    readonly ISessionSource source;
    readonly MachineInfo machine;
    readonly PushStore store;
    readonly PushOptions options;
    readonly Action<string> log;
    readonly TimeProvider time;
    readonly RemoteAuthorization? trust;
    readonly object gate = new();
    readonly Dictionary<string, Tracked> sessions = new(StringComparer.Ordinal);
    readonly List<Outgoing> outbox = [];
    // The question each device was last notified of per session, while it is still on that
    // device: a resolved notice goes only where there is something to replace.
    readonly Dictionary<(string Device, string Session), string> shownOn = [];
    // S2b: failures counted in the open window, and when it closes. In memory only: a count, never an id or text.
    int failuresPending;
    DateTimeOffset? failuresAt;
    // Who answered a question from a client: that device needs no notice that it was answered.
    readonly Dictionary<(string Session, string Question), string> answeredBy = [];
    // When each device was last sent a finished notice per session, for FinishedCollapse.
    readonly Dictionary<(string Device, string Session), DateTimeOffset> finishedSent = [];
    // When each sign-in notice (PushNotice.SignInKey) was last made, while its sessions still need sign-in.
    readonly Dictionary<string, DateTimeOffset> signInSent = new(StringComparer.Ordinal);
    // The launches already told of their folder-trust question (LaunchOf), with how many devices each was queued for.
    readonly Dictionary<string, int> trustSent = new(StringComparer.Ordinal);
    readonly Queue<DateTimeOffset> recent = new();
    // #913 rule 3: the sessions in the grouped notice, each with its question, while that is pending.
    readonly Dictionary<string, string> grouped = new(StringComparer.Ordinal);
    // The burst window: until when it is open, and the session whose question went on its own and
    // opened it.
    DateTimeOffset burstUntil = DateTimeOffset.MinValue;
    string? burstLead;
    // Whether the grouped notice has alerted in this window: what changes it after that is silent.
    bool burstAlerted;
    bool groupChanged;
    // A session joined the group since it was last made: only that may alert.
    bool groupGrew;
    // A grouped notice was made since the last was withdrawn.
    bool groupOut;
    // The devices an alerting grouped notice was made for that has not reached them yet: whatever
    // replaces it before it goes (a session joining while the relay is down, rate-limited or retrying)
    // alerts for them in its place, so a burst is never only ever said silently.
    readonly HashSet<string> groupAlertOwed = new(StringComparer.Ordinal);
    readonly SemaphoreSlim wake = new(0);
    IPushSender? sender;
    long accountGeneration;
    // The account the host last signed in as (null until a sign-in while running).
    string? signedIn;
    // A sender whose connection failed a push: nothing more is tried on it, and the next
    // Attach (a new connection) sends what it could not.
    IPushSender? broken;
    CancellationTokenSource? stop;
    Task loop = Task.CompletedTask;

    sealed class Tracked
    {
        public Session? Last;
        public bool Removed;
        public Due? Due;
        // The question on devices now (notified, not yet resolved).
        public string? Shown;
        // The question a finished notice made due has replaced, until that notice goes: one that
        // is then withdrawn or dropped never replaced it on the device, so it is Shown again and
        // resolved (Unreplaced).
        public string? Replaced;
        public string? FinishedKey;
        // The main agent's answer as last seen outside a wait on a delegate: answering a
        // delegate's question while the main agent stayed idle ends no turn of its.
        public string? MainKey;
        public bool MainRunning;
        // Clearing attention does not revive watch offers from the failed idle episode.
        public DateTimeOffset? FailedWatchEpisode;
        public readonly HashSet<string> Notified = new(StringComparer.Ordinal);
        public readonly Queue<string> NotifiedOrder = new();
        // #913 rule 5: when this needsYou episode's reminder is due, and the devices (with the grant
        // each had) its first notice went to. Reminded once it went, until the session leaves
        // needsYou; RemindedQuestion keeps a question that went away and came back from going twice.
        public DateTimeOffset? RemindAt;
        public Dictionary<string, TrustedPeerLease?>? RemindTo;
        public bool Reminded;
        public string? RemindedQuestion;
        // Which needsYou episode this is: a reminder queued in an earlier one is never sent (sr2-1020).
        public int Episode;
    }

    // FromStart: a question already pending when the host started, notified again as itself (sr-1020).
    // Since: when what it says was first seen, for the push log's timeline (#1190); At when unset.
    sealed record Due(NoticeKind Kind, DateTimeOffset At, string? Question, bool FromStart = false)
    {
        public DateTimeOffset? Since { get; init; }
        public DateTimeOffset Queued => Since ?? At;
    }

    sealed class Outgoing
    {
        public required string Device;
        public required string Session;
        public required NoticeKind Kind;
        public string? Question;
        public required byte[] Plain;
        public required int Ttl;
        public required string Urgency;
        public required string Topic;
        public required DateTimeOffset Created;
        public DateTimeOffset NotBefore;
        public int Attempts;
        public TrustedPeerLease? Grant;
        // A finished notice waiting out FinishedCollapse.
        public bool Collapsed;
        // A grouped notice that alerts.
        public bool Alerts;
        // A question's reminder, and the episode it reminds of: checked again as it goes.
        public bool Reminder;
        public int Episode;
        // A machine notice's: set once it has been sent, or never will be (NotifyMachine).
        public TaskCompletionSource? Settled;
        // For the push log's timeline (#1190): when what it says was first seen (Created when
        // unset), and when its latest attempt was handed to the relay.
        public DateTimeOffset? Queued;
        public DateTimeOffset? SentAt;
        public IReadOnlyList<WatchNotice>? Watch;
    }

    // Whether a device has the app on screen now, subscribed to this host (SessionService.Watching).
    public Func<string, bool>? Watching { get; set; }
    // What the account's devices say they show (SessionService.Presences), for InUse.
    public Func<IReadOnlyList<DevicePresence>>? Presences { get; set; }
    // Told how each question notice went to each device, under the notifier's lock: it must not block.
    public Action<PushNoticeOutcome>? NoticeOutcome { get; set; }
    // The folder-trust questions launched agents wait on now (LaunchService.TrustQuestions): host-local, they belong to pending launches and
    // have no session. Null when this host cannot launch.
    public Func<IReadOnlyList<TrustQuestion>>? TrustQuestions { get; set; }

    public PushNotifier(ISessionSource source, MachineInfo machine, PushStore store, PushOptions? options = null, Action<string>? log = null, TimeProvider? time = null,
        RemoteAuthorization? trust = null)
    {
        this.source = source;
        this.machine = machine;
        this.store = store;
        this.options = options ?? new PushOptions();
        this.log = log ?? (_ => { });
        this.time = time ?? TimeProvider.System;
        this.trust = trust;
        source.Changed += OnChanged;
        var now = this.time.GetUtcNow();
        lock (gate)
        {
            // When each sign-in notice last went, before a restart: still due only hourly.
            foreach (var (key, at) in store.SignIns) { signInSent[key] = at; }
            // What is already true when the host starts is the baseline: a turn that finished
            // before is not news. A question already pending is notified, as agent-ha-bridge's
            // daemon does after a restart, since nothing else would ever tell the phone.
            foreach (var s in source.Snapshot())
            {
                if (sessions.ContainsKey(s.Id)) { continue; }
                var t = sessions[s.Id] = new Tracked { Last = s, MainKey = MainKey(s), MainRunning = s.WaitingOn is null && s.Status is SessionStatus.Working or SessionStatus.Waiting };
                if (s.Question is { } q) { t.Due = new Due(NoticeKind.Question, now + this.options.QuestionDelay, q.Id, FromStart: true) { Since = now }; }
            }
        }
    }

    public int Subscribers => store.Count;

    bool CurrentPersonGrant(string device, TrustedPeerLease? grant) => trust is not { Enabled: true } ||
        (grant is { Role: TrustedPeerStore.Person } && trust.Store.Current(grant, store.Account)
            && BlobFormat.FromBase64Url(grant.PublicKey) is { } key && Wire.DeviceId(key) == device);

    bool MayNotify(PushSubscriber subscriber) => CurrentPersonGrant(subscriber.Device, subscriber.Grant);

    public void RevalidateTrust()
    {
        if (trust is not { Enabled: true }) { return; }
        lock (gate)
        {
            foreach (var subscriber in store.All)
            {
                if (MayNotify(subscriber)) { continue; }
                store.RemoveIfEndpoint(subscriber.Device, subscriber.Endpoint);
                Forget(subscriber.Device);
            }
            var lapsed = store.AllApns.Where(r => !CurrentPersonGrant(r.Device, r.Grant)).ToList();
            if (lapsed.Count == 0) { apnsRetryDelay = ApnsRetryFirst; return; }
            var now = time.GetUtcNow();
            if (now < apnsRetryAt) { return; }
            try
            {
                store.RemoveApnsMany(lapsed);
                apnsRetryDelay = ApnsRetryFirst;
            }
            catch (InvalidOperationException)
            {
                // Restored on disk and in memory; tried again after a growing pause, not on
                // every trust change, and List and send already leave these out.
                log($"could not remove {lapsed.Count} native registration(s) after a lost grant; retrying in {apnsRetryDelay}");
                apnsRetryAt = now + apnsRetryDelay;
                apnsRetryDelay = TimeSpan.FromTicks(Math.Min(apnsRetryDelay.Ticks * 2, ApnsRetryMost.Ticks));
            }
        }
    }

    static readonly TimeSpan ApnsRetryFirst = TimeSpan.FromMinutes(1);
    static readonly TimeSpan ApnsRetryMost = TimeSpan.FromMinutes(5);
    DateTimeOffset apnsRetryAt;
    TimeSpan apnsRetryDelay = ApnsRetryFirst;

    // Outgoing notices not yet sent; tests read it.
    internal int Pending { get { lock (gate) { return outbox.Count; } } }
    internal Action? BeforeNativeRequest { get; set; }
    internal Action? BeforeBrowserRequest { get; set; }

    public void Start()
    {
        if (stop is not null) { return; }
        stop = new CancellationTokenSource();
        loop = Task.Run(() => RunAsync(stop.Token));
    }

    // The host signed in as this account. Even a return to the same account discards what
    // was begun under the one in between, so a native request in flight is not saved. A fresh
    // credential for the account already signed in is no change: what is in flight goes through.
    public void AccountChanged(string accountId)
    {
        lock (gate)
        {
            var same = (signedIn ?? store.Account) == accountId;
            signedIn = accountId;
            if (!same) { Bind(accountId); }
        }
        Signal();
    }

    // Program's account switch: the push file is kept to the new account even with push off,
    // so a later start as the old account cannot bring its registrations back.
    public static void AccountChanged(PushNotifier? push, string path, string accountId, Action<string>? log = null)
    {
        if (push is not null) { push.AccountChanged(accountId); }
        else { _ = PushStore.Load(path, accountId, log); }
    }

    // Program's start: the push file is kept to the signed-in account; the setting decides only whether a notifier runs.
    internal static PushNotifier? Open(bool enabled, string path, string? accountId, Func<PushStore, PushNotifier> create, Action<string>? log = null)
    {
        var store = PushStore.Load(path, accountId, log);
        return enabled ? create(store) : null;
    }

    void Bind(string accountId)
    {
        Interlocked.Increment(ref accountGeneration);
        if (store.Account == accountId) { return; }
        var dropped = store.Bind(accountId);
        if (dropped > 0) { log($"signed in to another account: dropped {dropped} push subscription(s)"); }
        outbox.Clear();
        shownOn.Clear();
        // The new account's devices have heard nothing yet.
        signInSent.Clear();
    }

    // A new relay connection. Subscriptions saved for another account are dropped, and
    // anything the previous connection could not send goes now.
    public void Attach(IPushSender next)
    {
        lock (gate)
        {
            // A connection that began before a sign-in still carries the account before: it
            // never rebinds to it; the reconnect as the new account follows.
            if (signedIn is not null && next.AccountId != signedIn)
            {
                log("ignored a relay connection for the account before the sign-in");
                return;
            }
            if (store.Account != next.AccountId) { Bind(next.AccountId); }
            sender = next;
            broken = null;
        }
        Signal();
    }

    // A client replied to a session (session.reply delivered or typed): the person is waiting for
    // the turn it starts, so its finished notice is not held back by FinishedCollapse.
    public void Replied(string device, string session)
    {
        lock (gate) { finishedSent.Remove((device, session)); }
    }

    // A quiet notice about the machine itself (manage.*, docs/protocol/v1-sessions.md, "Managing a
    // machine", Q-O3): a person restarted it or repaired its hooks from one of their devices, so their
    // other devices hear of it, silently, naming the machine and who, never a value. It is a record to
    // keep, so it goes as a finished notice of class done: silent everywhere, and kept in the tray.
    // As resolved it was withdrawn the moment the PWA's worker showed it (Codex on #886). It names no
    // session, so a tap opens the machine only. The task ends once each device has been sent it, or
    // will not be.
    public const string MachineNotice = "~manage";

    Task IManageNotices.Notify(string exceptDevice, string machineName, string body) => NotifyMachine(exceptDevice, machineName, body);

    // Session watch S2 (docs/design/session-watch.md, "Delivery"): the host's own digest of stuck sessions, ONE per machine per pass, to every
    // device that wants questions. It goes in the needs-you class and question kind like the folder-trust notice, in the words the watch
    // built (the caller never passes a session title or what an agent said), visible, with one slot per device so a newer digest
    // replaces an older one that has not gone yet.
    public const string WatchKey = "~watch";

    public void NotifyWatch(string title, string body, IReadOnlyList<WatchNotice>? notices = null) => NotifyNeedsYou(WatchKey, title, body, notices);

    // Whether the watch now explains a vanish (WatchOwners.Ended): a queued R3 it explains is never sent (#6584).
    public Func<string, bool>? MissingExplained { get; set; }

    // Whether a queued R5 host notice's condition still holds (HostHealthNotices.StillTrue); a cleared one is never sent (#6579).
    public Func<WatchNotice, bool>? HostStillTrue { get; set; }

    // FABLE-TURNS-REVIEW step 2 (HeldMailNotice): urgent mail held behind a headless turn past ten minutes, in the watch digest's class and
    // kind but its own slot, so neither replaces the other.
    public const string HeldKey = "~held";

    public void NotifyHeld(string title, string body) => NotifyNeedsYou(HeldKey, title, body, null);

    void NotifyNeedsYou(string key, string title, string body, IReadOnlyList<WatchNotice>? notices)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            foreach (var sub in store.All)
            {
                if (!MayNotify(sub)) { continue; }
                // #10081: a watch digest carries only the notices this device's filters want, in its own words; none wanted, nothing sent.
                var kept = notices is null ? null : Wanted(sub, notices);
                var digest = kept is null ? null : WatchDigest.Compose(kept, WatchDigest.SessionLabel);
                if (kept is null && !sub.Wants(NoticeKind.Question, key)) { continue; }
                outbox.RemoveAll(o => o.Device == sub.Device && o.Session == key);
                if (kept is not null && digest is null) { continue; }
                outbox.Add(new Outgoing
                {
                    Device = sub.Device,
                    Session = key,
                    Kind = NoticeKind.Question,
                    Plain = WatchMessage(sub, key, digest?.Title ?? title, digest?.Body ?? body, now, kept),
                    Watch = kept,
                    Ttl = (int)options.QuestionTtl.TotalSeconds,
                    // #10326: a digest of only finished or idle sessions is news, not a call to act.
                    Urgency = kept is not null && WatchDigest.IsPassive(kept) ? "normal" : "high",
                    Topic = PushNotice.Topic(machine.Id, key),
                    Created = now,
                    NotBefore = now,
                    Grant = sub.Grant,
                });
            }
        }
        Signal();
    }

    byte[] WatchMessage(PushSubscriber sub, string key, string title, string body, DateTimeOffset at, IReadOnlyList<WatchNotice>? notices) => PushNotice.Serialize(PushNotice.Fit(new PushMessage
    {
        Notification = new PushNotification
        {
            Title = title,
            Body = body,
            // A finished session first, else an idle one (R2): neither is in Needs you, so each opens its session.
            Navigate = (notices?.FirstOrDefault(n => n.Rule == WatchRule.Finished) ?? notices?.FirstOrDefault(n => n.Rule == WatchRule.Idle)) is { } open
                ? PushNotice.NavigateMachine(sub.App, machine.Id, clearViewRouting: true) + $"&session={Uri.EscapeDataString(open.Session)}"
                : PushNotice.NavigateNeedsYou(sub.App, machine.Id),
            Tag = PushNotice.Tag(machine.Id, key),
            Silent = Passive(notices) ? true : null,
            Data = Passive(notices)
                ? new PushNoticeData { Kind = NoticeKind.Finished, Machine = machine.Id, Session = "", Class = NotificationClass.Done, At = at }
                : new PushNoticeData { Kind = NoticeKind.Question, Machine = machine.Id, Session = "", Class = NotificationClass.NeedsYou, At = at },
        },
    }));

    static bool Passive(IReadOnlyList<WatchNotice>? notices) => notices is not null && WatchDigest.IsPassive(notices);

    // #10081: which watch notices a device's filters want. A prompt is a question about its session; an idle, missing or finished
    // session is that session's finished turn; a host notice (R5) is about the machine, so it keeps the whole-digest question check.
    static WatchNotice[] Wanted(PushSubscriber sub, IEnumerable<WatchNotice> notices) => [.. notices.Where(n => n.Rule switch
    {
        WatchRule.Host => sub.Wants(NoticeKind.Question, WatchKey),
        WatchRule.Prompt => sub.Wants(NoticeKind.Question, n.Session),
        _ => sub.Wants(NoticeKind.Finished, n.Session),
    })];

    bool RefreshWatch(Outgoing outgoing, PushSubscriber sub)
    {
        if (outgoing.Watch is not { } notices) { return true; } // The separate "watch stopped" notice has no session episode.
        // Each notice is kept only while what it says is still true: the same prompt, the same idle episode (R2), still gone (R3), still finished (R4).
        // R5 host notices (#6579) are about the machine, not discovery: each is kept while its host condition still holds.
        var current = Wanted(sub, notices).Where(n => n.Rule == WatchRule.Host ? HostStillTrue?.Invoke(n) != false : source.Held is null && (n.Rule, source.Get(n.Session)) switch
        {
            (WatchRule.Missing, var s) => s is null && MissingExplained?.Invoke(n.Session) != true,
            (WatchRule.Idle, var s) => s is { Status: SessionStatus.Idle } && s.StatusSince == n.Since,
            (WatchRule.Prompt, var s) => s is { Status: SessionStatus.Waiting } && s.StatusSince == n.Since && s.Question?.Id == n.Question,
            (WatchRule.Finished, { } s) => s.Status == SessionStatus.Idle && s.StatusSince == n.Since && s.Question is null && !Failed(s)
                && sessions.GetValueOrDefault(s.Id)?.FailedWatchEpisode != n.Since,
            _ => false,
        }).ToArray();
        if (WatchDigest.Compose(current, WatchDigest.SessionLabel) is not { } digest) { return false; }
        outgoing.Watch = current;
        outgoing.Plain = WatchMessage(sub, WatchKey, digest.Title, digest.Body, outgoing.Created, current);
        outgoing.Urgency = WatchDigest.IsPassive(current) ? "normal" : "high";
        return true;
    }

    public Task NotifyMachine(string exceptDevice, string title, string body, bool silent = true)
    {
        var sent = new List<Task>();
        lock (gate)
        {
            var now = time.GetUtcNow();
            foreach (var sub in store.All)
            {
                if (sub.Device == exceptDevice || !MayNotify(sub)) { continue; }
                var app = sub.App;
                var hash = app.IndexOf('#');
                if (hash >= 0) { app = app[..hash]; }
                var message = PushNotice.Fit(new PushMessage
                {
                    Notification = new PushNotification
                    {
                        Title = title,
                        Body = body,
                        Navigate = app + (app.Contains('?') ? "&" : "?") + $"host={Uri.EscapeDataString(machine.Id)}",
                        Tag = PushNotice.Tag(machine.Id, MachineNotice),
                        Silent = silent,
                        Data = new PushNoticeData { Kind = NoticeKind.Finished, Class = NotificationClass.Done, Machine = machine.Id, Session = "", At = now },
                    },
                });
                foreach (var replaced in outbox.Where(o => o.Device == sub.Device && o.Session == MachineNotice)) { replaced.Settled?.TrySetResult(); }
                outbox.RemoveAll(o => o.Device == sub.Device && o.Session == MachineNotice);
                var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                sent.Add(settled.Task);
                outbox.Add(new Outgoing
                {
                    Device = sub.Device,
                    Session = MachineNotice,
                    // Resolved here, in the outbox, so none of the finished turn's rules (a device
                    // on screen, a failed turn, the collapse) hold it back.
                    Kind = NoticeKind.Resolved,
                    Plain = PushNotice.Serialize(message),
                    Ttl = (int)options.FinishedTtl.TotalSeconds,
                    Urgency = "normal",
                    Topic = PushNotice.Topic(machine.Id, MachineNotice),
                    Created = now,
                    NotBefore = now,
                    Grant = sub.Grant,
                    Settled = settled,
                });
            }
        }
        Signal();
        return Task.WhenAll(sent);
    }

    // A client answered a question (session.answer delivered or typed): its device is where
    // the answer was given, so it gets no notice that the question was answered.
    public void Answered(string device, string session, string question)
    {
        lock (gate)
        {
            // Only a question that was notified gets a resolved notice to skip.
            if (sessions.GetValueOrDefault(session)?.Shown == question) { answeredBy[(session, question)] = device; }
            if (shownOn.GetValueOrDefault((device, session)) == question) { shownOn.Remove((device, session)); }
            // A question notice still waiting for this device would only announce what it did.
            outbox.RemoveAll(o => o.Device == device && o.Session == session && o.Kind == NoticeKind.Question && o.Question == question);
            // The person is back at this session: the turn that follows is notified at once.
            finishedSent.Remove((device, session));
        }
    }

    // Whether hello offers push.apns: with pins on, only a channel leased to a person; with pins
    // off, only a device the relay lists under a person kind may use it, so only one is offered it.
    public bool OffersApns(SecureChannel channel) => trust?.Enabled == true
        ? trust.ChannelLease(channel)?.Role == TrustedPeerStore.Person : PushPeer.Of(channel).IsPerson;

    // push.subscribe, push.unsubscribe and push.list; null for any other op. Only a channel
    // through the relay can carry them: the account boundary they rely on is the relay's, and
    // an app on this machine needs no Web Push to hear from its own host.
    public Task<object?> HandleAsync(IProtocolChannel channel, string op, JsonElement data) =>
        Task.FromResult(!op.StartsWith("push.", StringComparison.Ordinal) ? null
            : channel is SecureChannel secure ? Handle(PushPeer.Of(secure), op, data,
                op is ApnsPushRequest.Subscribe or ApnsPushRequest.Unsubscribe or ApnsPushRequest.List ? secure : null)
            : throw new InvalidOperationException("notifications are for devices that reach this host through the relay"));

    internal object? Handle(PushPeer peer, string op, JsonElement data, SecureChannel? channel = null)
    {
        if (op is not (Ops.PushSubscribe or Ops.PushUnsubscribe or Ops.PushList
            or ApnsPushRequest.Subscribe or ApnsPushRequest.Unsubscribe or ApnsPushRequest.List)) { return null; }
        // Push goes straight to a device, around the relay's account boundary, so the host
        // keeps it itself: only a device of the account this host is signed in to, which that
        // account's relay connection lists, may register, list or remove.
        var generation = Volatile.Read(ref accountGeneration);
        var account = store.Account;
        if (account is null || peer.AccountId != account || !peer.InAccount)
        {
            throw new InvalidOperationException("notifications are only for devices of this host's own account");
        }
        var grant = trust?.Enabled == true
            ? channel is null ? trust.Lease(peer.PublicKey, peer.AccountId) : trust.ChannelLease(channel)
            : null;
        if (trust?.Enabled == true && (grant?.Role != TrustedPeerStore.Person
            || peer.PublicKey is null || Wire.DeviceId(peer.PublicKey) != peer.Device))
        {
            throw new InvalidOperationException("notifications require a current full-key person pin");
        }
        var native = op is ApnsPushRequest.Subscribe or ApnsPushRequest.Unsubscribe or ApnsPushRequest.List;
        // Native push is for a person's iPhone: with pins off, only a device the relay lists under a person kind.
        if (native && trust?.Enabled != true && !peer.IsPerson)
        {
            throw new InvalidOperationException("native notifications are only for your own phone, browser or app");
        }
        if (native) { BeforeNativeRequest?.Invoke(); } else { BeforeBrowserRequest?.Invoke(); }
        switch (op)
        {
            case Ops.PushSubscribe:
                {
                    var request = Read<PushSubscribeRequest>(data, "push.subscribe needs an endpoint, keys and an app URL");
                    if (Problem(request) is { } problem) { throw new ArgumentException(problem); }
                    var name = Clean(request.Device) ?? Clean(peer.Name) ?? "device";
                    lock (gate)
                    {
                        RequireRegistrationAccount(generation, peer.AccountId);
                        if (trust?.Enabled == true && store.Get(peer.Device)?.Grant != grant) { Forget(peer.Device); }
                        store.Put(new PushSubscriber(peer.Device, name, request.Endpoint, request.Keys.P256dh, request.Keys.Auth, request.App, time.GetUtcNow(), grant, request.Notify));
                    }
                    log($"push subscription from {name} ({peer.Device[..Math.Min(8, peer.Device.Length)]}, {new Uri(request.Endpoint).Host}); {store.Count} in all");
                    // A sign-in notice held back for want of any device to tell goes to this one now.
                    Signal();
                    return new PushSubscribeResult(true, store.Count);
                }
            case Ops.PushUnsubscribe:
                {
                    var request = data.ValueKind == JsonValueKind.Object ? Read<PushUnsubscribeRequest>(data, "push.unsubscribe takes an optional endpoint") : new PushUnsubscribeRequest();
                    bool removed;
                    lock (gate) { RequireRegistrationAccount(generation, peer.AccountId); removed = store.Remove(peer.Device, request.Endpoint); Forget(peer.Device); }
                    if (removed) { log($"push subscription removed by {Clean(peer.Name) ?? peer.Device[..Math.Min(8, peer.Device.Length)]}; {store.Count} left"); }
                    return new PushUnsubscribeResult(removed);
                }
            case ApnsPushRequest.Subscribe:
                {
                    var request = ReadApns(op, data);
                    if (request is not { Target: { } target, Token: { } token, KeyId: { } keyId, Keys: { } keys })
                    {
                        throw new InvalidOperationException("validated native push request was incomplete");
                    }
                    var name = Clean(request.Device) ?? Clean(peer.Name) ?? "device";
                    int count;
                    lock (gate)
                    {
                        RequireRegistrationAccount(generation, peer.AccountId);
                        if (!CurrentPersonGrant(peer.Device, grant)) { throw new InvalidOperationException("native push request discarded because the person grant changed"); }
                        store.PutApns(new ApnsRegistration(peer.Device, name, target, token, keyId, keys.P256dh, keys.Auth, time.GetUtcNow(), grant));
                        count = store.ApnsCount;
                    }
                    log($"APNs registration from {name} ({peer.Device[..Math.Min(8, peer.Device.Length)]}) for {target}; {count} in all");
                    return new PushSubscribeResult(true, count);
                }
            case ApnsPushRequest.Unsubscribe:
                {
                    var request = ReadApns(op, data);
                    if (request.Target is not { } target) { throw new InvalidOperationException("validated native push request had no target"); }
                    bool removed;
                    int count;
                    lock (gate)
                    {
                        RequireRegistrationAccount(generation, peer.AccountId);
                        if (!CurrentPersonGrant(peer.Device, grant)) { throw new InvalidOperationException("native push request discarded because the person grant changed"); }
                        removed = store.RemoveApns(peer.Device, target);
                        count = store.ApnsCount;
                    }
                    if (removed) { log($"APNs registration removed by {Clean(peer.Name) ?? peer.Device[..Math.Min(8, peer.Device.Length)]} for {target}; {count} left"); }
                    return new PushUnsubscribeResult(removed);
                }
            case ApnsPushRequest.List:
                ReadApns(op, data);
                lock (gate)
                {
                    RequireRegistrationAccount(generation, peer.AccountId);
                    if (!CurrentPersonGrant(peer.Device, grant)) { throw new InvalidOperationException("native push request discarded because the person grant changed"); }
                    return new PushListResult([.. store.AllApns.Where(s => CurrentPersonGrant(s.Device, s.Grant)).Select(s => new PushDevice(s.Device, s.Name, $"apns:{s.Target}", s.Since, s.Device == peer.Device))]);
                }
            default:
                lock (gate)
                {
                    RequireRegistrationAccount(generation, peer.AccountId);
                    return new PushListResult([.. store.All.Select(s => new PushDevice(s.Device, s.Name, ServiceOf(s.Endpoint), s.Since, s.Device == peer.Device))]);
                }
        }
    }

    // Called under gate: switching away and back still invalidates work from the old binding.
    void RequireRegistrationAccount(long generation, string account)
    {
        if (generation != accountGeneration || account != store.Account)
        {
            throw new InvalidOperationException("push registration discarded because the account changed");
        }
    }

    static ApnsPushRequest ReadApns(string op, JsonElement data)
    {
        try { return ApnsPushRequest.Read(op, data); }
        catch (JsonException e) { throw new ArgumentException("invalid native push request", e); }
    }

    static T Read<T>(JsonElement data, string what)
    {
        try { return data.Deserialize<T>(ProtocolJson.Options) ?? throw new ArgumentException(what); }
        catch (JsonException) { throw new ArgumentException(what); }
    }

    // Checked when it arrives, where it is cheap: a bad key would only fail at the next push.
    internal static string? Problem(PushSubscribeRequest r)
    {
        if (!WebUrl(r.Endpoint, 2048)) { return "endpoint must be an https URL"; }
        if (r.Keys is not { P256dh.Length: > 0, Auth.Length: > 0 }) { return "keys must have p256dh and auth"; }
        try
        {
            var p256dh = B64Url.Decode(r.Keys.P256dh);
            if (p256dh.Length != 65) { return "keys.p256dh must be an uncompressed P-256 point"; }
            P256KeyPair.AssertOnCurve(p256dh);
            if (B64Url.Decode(r.Keys.Auth).Length != 16) { return "keys.auth must be 16 bytes"; }
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException)
        {
            return "keys must be base64url: p256dh a P-256 point, auth 16 bytes";
        }
        if (!WebUrl(r.App, 1024)) { return "app must be an https URL"; }
        if (r.Notify is { } n)
        {
            if ((object?)n.PinnedSessions is null) { return "notify.pinnedSessions must be a list"; }
            if (n.PinnedSessions.Count > PushNotify.MaxPinned) { return $"notify.pinnedSessions has at most {PushNotify.MaxPinned} ids"; }
            if (n.PinnedSessions.Any(id => string.IsNullOrEmpty(id) || id.Length > PushNotify.MaxIdChars)) { return $"notify.pinnedSessions ids are 1 to {PushNotify.MaxIdChars} characters"; }
        }
        return null;
    }

    // https, or http to this machine for a test stack; never credentials in the URL.
    static bool WebUrl(string? s, int max) =>
        s is { Length: > 0 } && s.Length <= max && Uri.TryCreate(s, UriKind.Absolute, out var u) && u.UserInfo.Length == 0
        && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback));

    static string ServiceOf(string endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var u) ? u.Host : "";

    static string? Clean(string? name)
    {
        var s = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s.Length == 0 ? null : s.Length > 64 ? s[..64] : s;
    }

    void Forget(string device)
    {
        outbox.RemoveAll(o => o.Device == device);
        foreach (var k in finishedSent.Keys.Where(k => k.Device == device).ToList()) { finishedSent.Remove(k); }
        foreach (var k in shownOn.Keys.Where(k => k.Device == device).ToList()) { shownOn.Remove(k); }
        groupAlertOwed.Remove(device);
    }

    void OnChanged(object? _, SessionChange change)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            if (change.Kind == SessionChangeKind.Removed)
            {
                if (!sessions.TryGetValue(change.Id, out var t)) { return; }
                t.Removed = true;
                EndEpisode(t, change.Id);
                Recovered(SignInKeyOf(t.Last));
                t.Due = (t.Shown ?? grouped.GetValueOrDefault(change.Id)) is { } shown ? new Due(NoticeKind.Resolved, now, shown) : null;
                if (t.Due is null) { Drop(change.Id); }
            }
            else if (change.Session is { } s) { Observe(s, now); }
        }
        Signal();
    }

    void Observe(Session s, DateTimeOffset now)
    {
        if (!sessions.TryGetValue(s.Id, out var t)) { sessions[s.Id] = t = new Tracked(); }
        var prev = t.Last;
        t.Last = s;
        t.Removed = false;
        if (SignInKeyOf(prev) is { } was && was != SignInKeyOf(s)) { Recovered(was); }
        // Out of needsYou the episode is over, and its reminder with it (#913 rule 5).
        if (!NeedsYou(s))
        {
            EndEpisode(t, s.Id);
            t.Reminded = false;
        }
        // The main agent's answer as it stood before any wait on a delegate began, and whether
        // its turn was running then.
        var baseline = t.MainKey;
        var wasRunning = t.MainRunning;
        // A turn that ended on an error or a failed sign-in did not finish (#845): it is idle,
        // truthfully, with the last turn's answer still beside it, and a finished notice quoted
        // that answer as if the new prompt had got it. None goes while the attention lasts: one
        // due or queued for the session is withdrawn here, before a delegate's question still
        // pending can return early, and every one is checked again as it is made and sent.
        if (Failed(s))
        {
            t.FailedWatchEpisode = s.StatusSince;
            if (t.Due is { Kind: NoticeKind.Finished }) { t.Due = null; }
            outbox.RemoveAll(o => o.Session == s.Id && o.Kind == NoticeKind.Finished);
            Unreplaced(t, now);
        }
        if (s.WaitingOn is null)
        {
            t.MainKey = MainKey(s);
            t.MainRunning = s.Status is SessionStatus.Working or SessionStatus.Waiting;
        }
        if (s.Question is { } q)
        {
            // Back before its resolution went out (it flickered while an answer was typed):
            // the question is still on devices, and still asked.
            if (t.Due is { Kind: NoticeKind.Resolved } r && r.Question == q.Id) { t.Due = null; }
            // Likewise once the resolution was made but is still waiting to be sent (the rate
            // limit, or the relay reconnecting): withdrawn, so the question stays on devices.
            if (t.Shown != q.Id && t.Notified.Contains(q.Id)
                && outbox.RemoveAll(o => o.Session == s.Id && o.Kind == NoticeKind.Resolved && o.Question == q.Id) > 0)
            {
                t.Shown = q.Id;
            }
            if (!t.Notified.Contains(q.Id) && !(t.Due is { Kind: NoticeKind.Question } d && d.Question == q.Id))
            {
                t.Due = new Due(NoticeKind.Question, now + options.QuestionDelay, q.Id) { Since = now };
            }
            // Still on devices (it flickered away and back, which ended the episode): reminded as if
            // notified now, unless it already was.
            else if (t.Shown == q.Id || grouped.GetValueOrDefault(s.Id) == q.Id) { Arm(t, s, q.Id, now); }
            return;
        }
        // Answered (or gone) before it was notified: nothing to say.
        if (t.Due is { Kind: NoticeKind.Question }) { t.Due = null; }
        // Waiting on a delegate (status rule 2) hides the main agent's turn: a turn finished
        // then if it was running when the wait began (it may have ended, its answer already
        // given, while the delegate asked), or if its answer is seen to have changed since.
        // With neither (a session first seen already waiting on one), nothing says a turn
        // ran. Sessions present at startup are seeded with theirs.
        var turnRan = prev is { Status: SessionStatus.Waiting, WaitingOn: not null }
            ? wasRunning || (baseline is { } before && MainKey(s) != before)
            : prev is { Status: SessionStatus.Working or SessionStatus.Waiting };
        if (!Failed(s) && s.Status == SessionStatus.Idle && turnRan
            && !string.IsNullOrWhiteSpace(OwnResponse(s)) && FinishedKey(s) != t.FinishedKey)
        {
            t.Due = new Due(NoticeKind.Finished, now + options.FinishedDelay, null) { Since = now };
        }
        // The turn carried on before the notice went: the person is at the machine.
        else if (s.Status != SessionStatus.Idle && t.Due is { Kind: NoticeKind.Finished }) { t.Due = null; }
        // A question on devices is no longer asked. Not at once: a turn that finishes soon
        // after replaces it with its own notice.
        if ((t.Shown ?? grouped.GetValueOrDefault(s.Id)) is { } shown && t.Due is null) { t.Due = new Due(NoticeKind.Resolved, now + options.QuestionDelay, shown) { Since = now }; }
    }

    static bool NeedsYou(Session s) => (s.Class ?? NotificationClasses.Of(s)) == NotificationClass.NeedsYou;

    // The episode's reminder is cancelled, and one already queued for a device withdrawn: answered on
    // one device, or ended, while the reminder went out to another, the next device was still sent an
    // alerting reminder of a question nobody waits on (sr2-1020).
    void EndEpisode(Tracked t, string id)
    {
        t.RemindAt = null;
        t.RemindTo = null;
        t.Episode++;
        outbox.RemoveAll(o => o.Session == id && o.Reminder);
    }

    // As a reminder goes: its question still pending in the same episode, which still needs the person.
    bool StillReminds(Outgoing o) => sessions.TryGetValue(o.Session, out var t) && !t.Removed && t.Episode == o.Episode
        && t.Last is { Question: { } q } s && q.Id == o.Question && NeedsYou(s);

    // A finished notice that replaced a question on devices did not go (#841): withdrawn or
    // dropped for a failed turn's attention, which holds back every device's. The answered
    // question is still on those devices, so it is Shown again and its resolution goes, only
    // where shownOn says it is, and only once it is no longer asked (MakeDue's Resolved case).
    void Unreplaced(Tracked t, DateTimeOffset now)
    {
        if (t.Replaced is not { } q) { return; }
        t.Replaced = null;
        t.Shown ??= q;
        t.Due ??= new Due(NoticeKind.Resolved, now, t.Shown);
    }

    static bool Failed(Session? s) => s?.Attention is { Kind: AttentionKind.Error or AttentionKind.SignInNeeded };

    static string FinishedKey(Session s) =>
        $"{s.Activity.TurnCount}:{MainKey(s)}";

    // The main agent's own answer, whatever the status: unlike turnCount, it reads the same
    // waiting and idle.
    static string MainKey(Session s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OwnResponse(s) ?? "")))[..16];

    // "Finished" is the main agent's turn only (subagents.md §7): its own response, never the
    // delegate's that may be the latest text.
    static string? OwnResponse(Session s) => s.Activity.Source?.Response is null ? s.Activity.Response ?? s.Activity.Own?.Response : s.Activity.Own?.Response;

    void Signal()
    {
        if (wake.CurrentCount == 0) { wake.Release(); }
    }

    async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try { wait = await PumpAsync(); }
            catch (Exception e)
            {
                log($"notifications: {e.GetType().Name}: {e.Message}");
                wait = TimeSpan.FromSeconds(1);
            }
            try { await wake.WaitAsync(wait, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    // Turns notices that are due into pushes, and sends what can be sent now. Returns how
    // long until there may be more to do.
    internal async Task<TimeSpan> PumpAsync()
    {
        RevalidateTrust();
        lock (gate) { MakeDue(time.GetUtcNow()); }
        while (true)
        {
            Outgoing next;
            PushSubscriber sub;
            IPushSender via;
            long generation;
            lock (gate)
            {
                generation = accountGeneration;
                var now = time.GetUtcNow();
                outbox.RemoveAll(o => o.Created + TimeSpan.FromSeconds(o.Ttl) < now && Dropped(o, "expired", now));
                var ready = outbox.FirstOrDefault(o => o.NotBefore <= now);
                if (ready is null || sender is not { Connected: true } s || s == broken) { return NextWake(now); }
                while (recent.Count > 0 && now - recent.Peek() >= TimeSpan.FromMinutes(1)) { recent.Dequeue(); }
                if (recent.Count >= options.MaxPerMinute) { return NextWake(now); }
                outbox.Remove(ready);
                if (store.Get(ready.Device) is not { } found) { Dropped(ready, "unsubscribed", now); ready.Settled?.TrySetResult(); continue; }
                if (ready.Reminder && !StillReminds(ready)) { Dropped(ready, "answered", now); continue; }
                // A finished notice that waited (the relay down, the rate limit, a retry, or
                // collapsed) is not sent to a device now on screen; a collapsed one only while
                // still true.
                // Nor while the session's turn ended in failure (#845), however it came back to
                // the outbox: a retry, or a reconnect, after the attention began.
                if (ready.Kind == NoticeKind.SignIn && !NeedSignIn().ContainsKey(ready.Session)) { Dropped(ready, "signed-in", now); continue; }
                if (ready.Kind == NoticeKind.Finished && Failed(sessions.GetValueOrDefault(ready.Session)?.Last))
                {
                    Dropped(ready, "turn-failed", now);
                    Unreplaced(sessions[ready.Session], now);
                    continue;
                }
                if (ready.Kind == NoticeKind.Finished && Sees(ready.Device, ready.Session)) { Dropped(ready, "on-screen", now); continue; }
                if (ready.Kind == NoticeKind.Finished && ready.Collapsed
                    && sessions.GetValueOrDefault(ready.Session) is not { Removed: false, Last: { Status: SessionStatus.Idle, Question: null } }) { Dropped(ready, "collapse-moved-on", now); continue; }
                if (InUse(ready, now) is { } inUse) { Dropped(ready, inUse, now); continue; }
                if (!MayNotify(found) || ready.Grant != found.Grant) { Dropped(ready, "not-allowed", now); ready.Settled?.TrySetResult(); continue; }
                // A disconnected relay, rate limit or retry can outlive a prompt, even on a quiet watch pass.
                if (!RefreshWatch(ready, found)) { Dropped(ready, "watch-moved-on", now); continue; }
                (next, sub, via) = (ready, found, s);
            }
            PushResult result;
            try
            {
                var encrypted = WebPushCrypto.Encrypt(next.Plain, sub.Subscription);
                lock (gate)
                {
                    if (!MayNotify(sub) || store.Get(sub.Device)?.Grant != next.Grant || next.Reminder && !StillReminds(next)) { next.Settled?.TrySetResult(); continue; }
                    var now = time.GetUtcNow();
                    while (recent.Count > 0 && now - recent.Peek() >= TimeSpan.FromMinutes(1)) { recent.Dequeue(); }
                    if (recent.Count >= options.MaxPerMinute)
                    {
                        if (generation == accountGeneration) { outbox.Insert(0, next); } else { next.Settled?.TrySetResult(); }
                        return NextWake(now);
                    }
                    recent.Enqueue(now);
                    next.SentAt = now;
                }
                result = await via.PushAsync(sub.Endpoint, encrypted, next.Ttl, next.Urgency, next.Topic);
            }
            catch (TimeoutException)
            {
                // The relay never said how the push went, but the connection is still up: it may
                // have gone, so it is tried again later rather than at once.
                lock (gate) { Sent(next, sub, new PushResult(0, "unreachable"), generation); }
                continue;
            }
            catch (Exception e) when (e is IOException or WebSocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
            {
                // The relay connection is going or gone. Kept for the next one; a resend that
                // duplicates a push that did get out only replaces it (same tag and topic).
                lock (gate)
                {
                    if (sender == via) { broken = via; }
                    // Not across a sign-in: Bind cleared the outbox of the account it was dequeued under.
                    if (generation == accountGeneration && MayNotify(sub) && store.Get(sub.Device)?.Grant == sub.Grant
                        && !outbox.Any(o => o.Device == next.Device && o.Session == next.Session)) { outbox.Insert(0, next); }
                    else if (generation != accountGeneration) { next.Settled?.TrySetResult(); }
                    log($"{Timeline(next)} sent={Ms((next.SentAt ?? time.GetUtcNow()) - QueuedAt(next))} outcome=relay-down");
                    log($"push to {sub.Name} not sent ({e.GetType().Name}); will send after reconnecting");
                    // Still wakes for notices coming due; sending waits for Attach.
                    return NextWake(time.GetUtcNow());
                }
            }
            catch (Exception e) when (e is CryptographicException or ArgumentException)
            {
                lock (gate) { Dropped(next, "unencryptable", time.GetUtcNow()); }
                log($"push to {sub.Name} could not be encrypted ({e.Message}); dropped");
                next.Settled?.TrySetResult();
                continue;
            }
            lock (gate) { Sent(next, sub, result, generation); }
        }
    }

    void Sent(Outgoing o, PushSubscriber sub, PushResult r, long generation)
    {
        var transient = r.Status is 429 or >= 500 || (r.Status == 0 && r.Error is "rate-limited" or "unreachable");
        // Sent before a sign-in: nothing from the old account is retried or recorded under the new one.
        var allowed = generation == accountGeneration && MayNotify(sub) && store.Get(sub.Device)?.Grant == sub.Grant;
        var outcome = r.Status is >= 200 and < 300 ? "delivered" : r.Status is 404 or 410 ? "gone" : !allowed ? "not-allowed"
            : transient && o.Attempts + 1 < options.MaxAttempts ? "retrying" : "refused";
        // The push service's status only: its error text stays on the lines below, as before.
        var answered = time.GetUtcNow();
        log($"{Timeline(o)} sent={Ms((o.SentAt ?? answered) - QueuedAt(o))} response={Ms(answered - QueuedAt(o))} status={r.Status} attempt={o.Attempts + 1} outcome={outcome}");
        if (o.Kind == NoticeKind.Question) { NoticeOutcome?.Invoke(new PushNoticeOutcome(o.Device, o.Session, o.Question, o.Kind, outcome)); }
        // Settled unless it is tried again below.
        if (!transient || o.Attempts + 1 >= options.MaxAttempts || !allowed) { o.Settled?.TrySetResult(); }
        if (!allowed) { return; }
        var key = (o.Device, o.Session);
        if (r.Status is >= 200 and < 300)
        {
            if (o.Kind == NoticeKind.Question && o.Question is { } q) { shownOn[key] = q; }
            else if (o.Kind == NoticeKind.Group)
            {
                shownOn[key] = GroupKey;
                // Its alert reached the device: what changes it from now is silent there.
                if (o.Alerts) { groupAlertOwed.Remove(o.Device); }
            }
            else { shownOn.Remove(key); }
            if (o.Kind == NoticeKind.Finished) { finishedSent[key] = time.GetUtcNow(); }
            // The hourly repeat counts from a notice that reached a device, and only that is kept
            // across a restart: one lost with the outbox is made again by the next host.
            if (o.Kind == NoticeKind.SignIn && signInSent.ContainsKey(o.Session))
            {
                signInSent[o.Session] = time.GetUtcNow();
                store.SignIn(o.Session, signInSent[o.Session]);
            }
            log($"notified {sub.Name}: {o.Kind.ToString().ToLowerInvariant()} for {o.Session[..Math.Min(8, o.Session.Length)]}");
            return;
        }
        if (r.Status is 404 or 410)
        {
            // The browser unsubscribed, or the subscription expired: it can never be used again.
            // Only that subscription: the device may have registered a new one while this push
            // was on its way, and that one, with what is queued for it, stays.
            if (store.RemoveIfEndpoint(o.Device, sub.Endpoint))
            {
                Forget(o.Device);
                log($"push subscription of {sub.Name} is gone ({r.Status}); removed");
            }
            return;
        }
        if (transient && ++o.Attempts < options.MaxAttempts)
        {
            o.NotBefore = time.GetUtcNow() + options.RetryDelay * Math.Pow(2, o.Attempts - 1);
            if (!outbox.Any(x => x.Device == o.Device && x.Session == o.Session)) { outbox.Add(o); }
            log($"push to {sub.Name}: {r.Status} {r.Error}; retrying");
            return;
        }
        // Refused for this device only: other devices' finished notices may still go, so the
        // answered question it left on this one is resolved here alone, never one asked again,
        // and never over a newer notice already waiting for it.
        if (o.Kind == NoticeKind.Finished && sessions.TryGetValue(o.Session, out var t) && t.Replaced is { } replaced
            && t.Last is { } last && last.Question?.Id != replaced && shownOn.GetValueOrDefault(key) == replaced
            && !outbox.Any(x => x.Device == o.Device && x.Session == o.Session))
        {
            Enqueue(last, NoticeKind.Resolved, replaced, [sub], ended: t.Removed);
        }
        log($"push to {sub.Name} refused: {r.Status} {r.Error}; dropped");
    }

    TimeSpan NextWake(DateTimeOffset now)
    {
        var times = new List<DateTimeOffset>();
        times.AddRange(sessions.Values.Where(t => t.Due is not null).Select(t => t.Due!.At));
        times.AddRange(sessions.Values.Where(t => t.RemindAt is not null).Select(t => t.RemindAt!.Value));
        if (failuresAt is { } failuresDue) { times.Add(failuresDue); }
        // Not one already past with no device to tell (SignIns made nothing), which woke the loop at
        // once, again and again. But one that came due while a push was in flight (#945) is only
        // made by the next pump: dropped, that push left nothing else to wake it, so the machine
        // went quiet until something unrelated did. With a device to tell, SignIns makes it or
        // forgets it, so waking for it cannot spin.
        var anyDevice = store.All.Any(MayNotify);
        times.AddRange(signInSent.Values.Select(sent => sent + options.SignInRepeat).Where(due => due > now || anyDevice));
        // Trust questions arrive with no session event, so while this host can launch it looks again every half minute.
        if (TrustQuestions is not null) { times.Add(now + TimeSpan.FromSeconds(30)); }
        if (sender is { Connected: true } s && s != broken)
        {
            // A notice held back by the rate limit is ready only once the window has room:
            // its own time is usually already past, and waking for it would spin.
            DateTimeOffset? room = recent.Count >= options.MaxPerMinute ? recent.Peek() + TimeSpan.FromMinutes(1) : null;
            times.AddRange(outbox.Select(o => room is { } r && r > o.NotBefore ? r : o.NotBefore));
        }
        if (times.Count == 0) { return Timeout.InfiniteTimeSpan; }
        var wait = times.Min() - now;
        return wait < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : wait > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait;
    }

    void MakeDue(DateTimeOffset now)
    {
        foreach (var (id, t) in sessions.ToList())
        {
            if (t.Due is not { } due || due.At > now) { continue; }
            t.Due = null;
            var s = t.Last;
            switch (due.Kind)
            {
                case NoticeKind.Question when !t.Removed && s?.Question?.Id == due.Question:
                    Remember(t, due.Question!);
                    // What the host found pending when it started is no burst (#913 rule 3): each was
                    // on devices as itself before the restart, under its own tag, and only its own notice
                    // gets the resolved that withdraws it there (shownOn). Grouped, an answer elsewhere
                    // left the old notice on the phone. Nor does it open a window that would group the
                    // next live question with what the person may already have seen.
                    if (due.FromStart || !Group(id, t, due.Question!, now))
                    {
                        t.Shown = due.Question;
                        // One of a burst's still counts in its group while pending, now with this question.
                        if (grouped.ContainsKey(id)) { grouped[id] = due.Question!; }
                        Enqueue(s!, NoticeKind.Question, due.Question, store.All, queued: due.Queued);
                        if (!due.FromStart && !InBurst(now))
                        {
                            (burstUntil, burstLead, burstAlerted) = (now + options.BurstWindow, id, false);
                            // What was answered of an earlier group, its resolution not reached yet, is
                            // no part of this burst: left in, a question joining it was counted with them,
                            // alerting.
                            foreach (var (was, _) in grouped.Where(g => !StillAsked(g.Key, g.Value)).ToList())
                            {
                                grouped.Remove(was);
                                groupChanged = true;
                            }
                        }
                    }
                    Arm(t, s!, due.Question!, now);
                    break;
                case NoticeKind.Finished when !t.Removed && s is { Status: SessionStatus.Idle, Question: null } && !Failed(s):
                    if (grouped.Remove(id)) { groupChanged = true; }
                    t.FinishedKey = FinishedKey(s);
                    t.Replaced = t.Shown ?? t.Replaced;
                    t.Shown = null;
                    var unseen = new List<PushSubscriber>();
                    foreach (var d in store.All)
                    {
                        if (!Sees(d.Device, id)) { unseen.Add(d); continue; }
                        if (MayNotify(d)) { log($"{Timeline(NoticeKind.Finished, id, d.Device, due.Queued, now)} dropped=on-screen at={Ms(now - due.Queued)}"); }
                        // Not sent, but what was waiting for that device (a question not yet
                        // delivered, a collapsed finished) is stale all the same.
                        outbox.RemoveAll(o => o.Device == d.Device && o.Session == id);
                    }
                    Enqueue(s, NoticeKind.Finished, null, unseen, queued: due.Queued);
                    // A device that filters this session's finished turns is sent none, so nothing replaces
                    // the question it was told: one still waiting to go is stale, and one it shows is withdrawn
                    // there, as a refused finished notice's would be (below).
                    foreach (var d in unseen.Where(d => !d.Wants(NoticeKind.Finished, id)))
                    {
                        outbox.RemoveAll(o => o.Device == d.Device && o.Session == id);
                        // Whatever question it shows, not only the one just answered: a later one may have been held back.
                        if (shownOn.TryGetValue((d.Device, id), out var shown))
                        {
                            Enqueue(s, NoticeKind.Resolved, shown, [d], ended: t.Removed, queued: due.Queued);
                        }
                    }
                    break;
                // Checked again as it goes: a question asked once more is not resolved.
                case NoticeKind.Resolved when s is not null && (t.Removed || s.Question?.Id != due.Question):
                    {
                        var q = due.Question!;
                        t.Shown = null;
                        if (grouped.GetValueOrDefault(id) == q) { grouped.Remove(id); groupChanged = true; }
                        var answerer = answeredBy.GetValueOrDefault((id, q));
                        answeredBy.Remove((id, q));
                        // A question notice that never left needs no follow-up: it just goes.
                        outbox.RemoveAll(o => o.Session == id && o.Kind == NoticeKind.Question && o.Question == q);
                        var to = store.All.Where(d => d.Device != answerer && shownOn.GetValueOrDefault((d.Device, id)) == q).ToList();
                        Enqueue(s, NoticeKind.Resolved, q, to, ended: t.Removed, queued: due.Queued);
                        break;
                    }
            }
            if (t.Removed && t.Due is null) { Drop(id); }
        }
        Remind(now);
        if (groupChanged) { Regroup(now); }
        SignIns(now);
        Trusts(now);
        Failures(now);
    }

    // The machine's delivery lane dropped or could not confirm a message (S2b). Counted, never described: the first
    // failure opens a window of FailuresWindow, and its end sends the count (Failures).
    public void NoteDeliveryFailure(int count = 1)
    {
        if (count < 1) { return; }
        lock (gate)
        {
            failuresPending = (int)Math.Min(int.MaxValue, (long)failuresPending + count);
            failuresAt ??= time.GetUtcNow() + options.FailuresWindow;
        }
        Signal();
    }

    // At the window's end: one count, to every device that turned delivery failures on (PushSubscriber.Wants: off unless
    // asked for). A device in use is told all the same, and it replaces a count still waiting for it. A window nobody
    // wants leaves nothing behind.
    void Failures(DateTimeOffset now)
    {
        if (failuresAt is not { } at || at > now) { return; }
        var count = failuresPending;
        (failuresPending, failuresAt) = (0, null);
        if (count < 1) { return; }
        foreach (var sub in store.All.Where(d => MayNotify(d) && d.Wants(NoticeKind.Failures, "")))
        {
            outbox.RemoveAll(o => o.Device == sub.Device && o.Session == PushNotice.FailuresKey);
            outbox.Add(new Outgoing
            {
                Device = sub.Device,
                Session = PushNotice.FailuresKey,
                Kind = NoticeKind.Failures,
                Plain = PushNotice.Serialize(FailuresMessage(count, sub.App, now)),
                Ttl = (int)options.FailuresTtl.TotalSeconds,
                Urgency = "normal",
                Topic = PushNotice.Topic(machine.Id, PushNotice.FailuresKey),
                Created = now,
                NotBefore = now,
                Grant = sub.Grant,
                Alerts = true,
            });
        }
    }

    // Always a visible notification (never silent), naming the machine and a count: no session, id or message text.
    internal PushMessage FailuresMessage(int count, string app, DateTimeOffset now) => PushNotice.Fit(new PushMessage
    {
        Notification = new PushNotification
        {
            Title = PushFailuresWords.Title,
            Body = PushFailuresWords.Body(count, machine.Name),
            Navigate = PushNotice.NavigateMachine(app, machine.Id),
            Tag = PushNotice.Tag(machine.Id, PushNotice.FailuresKey),
            Data = new PushNoticeData { Kind = NoticeKind.Failures, Machine = machine.Id, Session = "", Failures = count, At = now },
        },
    });

    // #913 rule 3: whether a burst window is open. It closes early once nothing in it is pending: a
    // question then is the first of a new burst, and goes as itself.
    // Only what is still pending counts, as the session shows now: a grouped question answered, or a
    // session gone, whose resolution this pump has not reached yet (the sessions are walked in the
    // order they were first seen) once kept the window open, and the next question joined a group
    // about to empty, silently, never alerting (sr2-1020).
    bool InBurst(DateTimeOffset now) => now < burstUntil && (grouped.Any(g => StillAsked(g.Key, g.Value)) || burstLead is { } lead
        && sessions.TryGetValue(lead, out var l) && l.Shown is { } shown && StillAsked(lead, shown));

    bool StillAsked(string id, string question) => sessions.TryGetValue(id, out var t) && !t.Removed && t.Last?.Question?.Id == question;

    // A question made due while a burst window is open joins the grouped notice, with the question
    // that opened the window, rather than going as itself. Not the session that opened it, nor one
    // whose own notice is on devices: a new question of that session replaces that notice.
    bool Group(string id, Tracked t, string question, DateTimeOffset now)
    {
        if (!InBurst(now) || id == burstLead || t.Shown is not null) { return false; }
        if (burstLead is { } lead && sessions.TryGetValue(lead, out var l) && l.Shown is { } shown && StillAsked(lead, shown))
        {
            groupGrew |= grouped.TryAdd(lead, shown);
        }
        groupGrew |= grouped.TryAdd(id, question);
        grouped[id] = question;
        groupChanged = true;
        return true;
    }

    // The grouped notice as it stands, replacing the one before in place: alerting the first time a
    // window adds to it, silently after and whenever one only leaves it. Withdrawn once none of its
    // questions is pending, as a resolved to the devices it reached.
    void Regroup(DateTimeOffset now)
    {
        var grew = groupGrew;
        groupChanged = false;
        groupGrew = false;
        outbox.RemoveAll(o => o.Session == GroupKey);
        var shownTo = store.All.Where(d => shownOn.ContainsKey((d.Device, GroupKey))).ToList();
        if (grouped.Count == 0)
        {
            if (!groupOut) { return; }
            groupOut = false;
            groupAlertOwed.Clear();
            EnqueueGroup(shownTo, NoticeKind.Resolved, 0, silent: true, now);
            return;
        }
        var silent = burstAlerted || !grew;
        if (!silent) { burstAlerted = true; }
        groupOut = true;
        EnqueueGroup(store.All, NoticeKind.Group, grouped.Count, silent, now);
    }

    // Silent is the notice's own; a device still owed the group's alert (one made for it that never
    // reached it, replaced here) gets it alerting all the same, until an alerting one is delivered.
    void EnqueueGroup(IReadOnlyList<PushSubscriber> to, NoticeKind kind, int count, bool silent, DateTimeOffset now)
    {
        foreach (var sub in to)
        {
            if (!MayNotify(sub) || !sub.Wants(kind, GroupKey)) { continue; }
            var alerts = kind == NoticeKind.Group && (!silent || groupAlertOwed.Contains(sub.Device));
            if (alerts) { groupAlertOwed.Add(sub.Device); }
            outbox.Add(GroupOutgoing(sub, kind, count, alerts, now));
        }
    }

    Outgoing GroupOutgoing(PushSubscriber sub, NoticeKind kind, int count, bool alerts, DateTimeOffset now) => new()
    {
        Device = sub.Device,
        Session = GroupKey,
        Kind = kind,
        Plain = PushNotice.Serialize(GroupMessage(kind, count, sub.App, now, silent: !alerts)),
        Ttl = (int)options.QuestionTtl.TotalSeconds,
        Urgency = alerts ? "high" : "normal",
        Topic = PushNotice.Topic(machine.Id, GroupKey),
        Created = now,
        NotBefore = now,
        Grant = sub.Grant,
        Alerts = alerts,
    };

    // The outbox's key, and the tag's part after the machine id, for the grouped notice: no session id
    // has this shape. Its own, not the first question's session's: that session's later notices
    // (resolved, finished, its next question) replace whatever its tag shows.
    const string GroupKey = "~needsyou";

    internal PushMessage GroupMessage(NoticeKind kind, int count, string app, DateTimeOffset now, bool silent) => PushNotice.Fit(new PushMessage
    {
        Notification = new PushNotification
        {
            // No agent text at all (#263): the machine's name and a count.
            Title = PushGroupWords.Title,
            Body = kind == NoticeKind.Group ? PushGroupWords.Body(count, machine.Name) : PushGroupWords.WithdrawnBody(machine.Name),
            Navigate = PushNotice.NavigateNeedsYou(app, machine.Id),
            Tag = PushNotice.Tag(machine.Id, GroupKey),
            Silent = silent ? true : null,
            Data = new PushNoticeData
            {
                Kind = kind, Machine = machine.Id, Session = "", Sessions = kind == NoticeKind.Group ? count : null,
                Class = kind == NoticeKind.Group ? NotificationClass.NeedsYou : null, At = now,
            },
        },
    });

    // #913 rule 5: the reminder of a session's needsYou episode is armed by its first question notice
    // (grouped or not), for the devices that notice went to, unless the episode has had its one.
    void Arm(Tracked t, Session s, string question, DateTimeOffset now)
    {
        if (t.RemindAt is not null || t.Reminded || t.RemindedQuestion == question || options.ReminderAfter <= TimeSpan.Zero || !NeedsYou(s)) { return; }
        t.RemindAt = now + options.ReminderAfter;
        t.RemindTo = store.All.Where(MayNotify).ToDictionary(d => d.Device, d => d.Grant, StringComparer.Ordinal);
    }

    // A reminder that comes due goes as the session's pending question's own notice again, with
    // data.reminder, if that question was notified and the session still needs the person. Only to
    // the devices its first notice went to that still hold the same grant: one revoked or paired
    // again since is not reminded of what it was never told under that grant.
    void Remind(DateTimeOffset now)
    {
        foreach (var t in sessions.Values)
        {
            if (t.RemindAt is not { } at || at > now) { continue; }
            var to = t.RemindTo;
            t.RemindAt = null;
            t.RemindTo = null;
            if (t.Removed || t.Last is not { Question: { } q } s || !NeedsYou(s) || !t.Notified.Contains(q.Id) || t.RemindedQuestion == q.Id) { continue; }
            (t.Reminded, t.RemindedQuestion) = (true, q.Id);
            // On devices as itself from now, so its answer resolves it there.
            t.Shown = q.Id;
            Enqueue(s, NoticeKind.Question, q.Id, [.. store.All.Where(d => to is not null && to.TryGetValue(d.Device, out var g) && g == d.Grant)], reminder: true);
        }
    }

    // The sign-in notice a session counts toward (PushNotice.SignInKey), or null. Not one whose
    // sign-in has finished and is waiting for the session to show it (recovery pending): the person
    // has already acted.
    static string? SignInKeyOf(Session? s) =>
        s is { Attention: { Kind: AttentionKind.SignInNeeded, Recovery: not RecoveryState.Pending } a } ? PushNotice.SignInKey(a.Agent ?? s.Agent, a.Account) : null;

    Dictionary<string, List<Session>> NeedSignIn() =>
        sessions.Values.Where(t => !t.Removed && SignInKeyOf(t.Last) is not null)
            .Select(t => t.Last!)
            .GroupBy(s => SignInKeyOf(s)!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

    // The last session of a sign-in notice no longer needs it, seen as it changes rather than at the
    // next pump: a new failure before that pump (one waits on a push in flight) was otherwise the
    // same incident, held back for the rest of the hour.
    void Recovered(string? key)
    {
        if (key is null || sessions.Values.Any(t => !t.Removed && SignInKeyOf(t.Last) == key)) { return; }
        ForgetSignIn(key);
    }

    static string TrustKey(string launch) => "~trust:" + launch;

    // A question's id changes (#4742); its agent and when its launch first asked do not (as #901 reads it). No folder in a key.
    static string LaunchOf(TrustQuestion q) => $"{q.Agent}@{q.AskedAt.UtcTicks}";

    // A folder-trust question waiting TrustWaitAfter is told once per launch, to every device, in the needs-you class and the question
    // kind, in words the host builds (the agent's name and the machine's, nothing the agent said, no folder). One answered or gone
    // before any copy went is forgotten with them all; once one has gone, that launch is never told again, whatever its list does.
    // With no device to tell, nothing has been said. One listed after the host stopped reading it (WasAskingAt) is never told anew.
    void Trusts(DateTimeOffset now)
    {
        if (TrustQuestions is not { } read) { return; }
        var waiting = read().DistinctBy(LaunchOf).ToDictionary(LaunchOf, StringComparer.Ordinal);
        foreach (var (launch, queued) in trustSent.Where(x => !waiting.ContainsKey(x.Key)).ToList())
        {
            // All of it still waiting: none went, so the launch may yet be told if its question is seen again.
            if (outbox.RemoveAll(o => o.Kind == NoticeKind.Question && o.Session == TrustKey(launch)) == queued) { trustSent.Remove(launch); }
        }
        foreach (var (launch, q) in waiting)
        {
            if (q.WasAskingAt is not null || trustSent.ContainsKey(launch) || now < q.AskedAt + options.TrustWaitAfter || !store.All.Any(MayNotify)) { continue; }
            trustSent[launch] = EnqueueTrust(launch, q, now);
        }
    }

    int EnqueueTrust(string launch, TrustQuestion q, DateTimeOffset now)
    {
        var key = TrustKey(launch);
        var queued = 0;
        foreach (var sub in store.All)
        {
            if (!MayNotify(sub) || !sub.Wants(NoticeKind.Question, key)) { continue; }
            var message = PushNotice.Fit(new PushMessage
            {
                Notification = new PushNotification
                {
                    Title = $"{AgentName(q.Kind)} on {machine.Name} needs a folder-trust answer",
                    Body = "A launched session is waiting for a folder-trust answer",
                    Navigate = PushNotice.NavigateNeedsYou(sub.App, machine.Id),
                    Tag = PushNotice.Tag(machine.Id, key),
                    Data = new PushNoticeData { Kind = NoticeKind.Question, Machine = machine.Id, Session = "", Class = NotificationClass.NeedsYou, At = now },
                },
            });
            outbox.RemoveAll(o => o.Device == sub.Device && o.Session == key);
            outbox.Add(new Outgoing
            {
                Device = sub.Device,
                Session = key,
                Kind = NoticeKind.Question,
                Plain = PushNotice.Serialize(message),
                Ttl = (int)options.QuestionTtl.TotalSeconds,
                Urgency = "high",
                Topic = PushNotice.Topic(machine.Id, key),
                Created = now,
                NotBefore = now,
                Grant = sub.Grant,
            });
            queued++;
        }
        return queued;
    }

    void ForgetSignIn(string key)
    {
        signInSent.Remove(key);
        store.SignIn(key, null);
        outbox.RemoveAll(o => o.Kind == NoticeKind.SignIn && o.Session == key);
    }

    // One notice per agent and account at once, again each SignInRepeat while it lasts; one whose
    // sessions are all signed in again (or gone) is forgotten, and anything of it still waiting
    // withdrawn, so the next failure notifies at once.
    void SignIns(DateTimeOffset now)
    {
        var groups = NeedSignIn();
        foreach (var key in signInSent.Keys.Where(k => !groups.ContainsKey(k)).ToList()) { ForgetSignIn(key); }
        foreach (var (key, affected) in groups)
        {
            if (signInSent.TryGetValue(key, out var sent) && now < sent + options.SignInRepeat) { continue; }
            // With no device to tell, nothing has been said: the first to subscribe hears it.
            if (!store.All.Any(MayNotify)) { continue; }
            signInSent[key] = now;
            EnqueueSignIn(key, affected, now);
        }
    }

    void EnqueueSignIn(string key, List<Session> affected, DateTimeOffset now)
    {
        var agent = affected[0].Attention!.Agent ?? affected[0].Agent;
        foreach (var sub in store.All)
        {
            if (!MayNotify(sub)) { continue; }
            var count = affected.Count;
            var message = PushNotice.Fit(new PushMessage
            {
                Notification = new PushNotification
                {
                    // ui.md §6.13: no account, code, URL or agent text, only the agent's name, the
                    // machine's and a count. The question sound (owner, 2026-11-04): it blocks every
                    // one of these sessions as a question would, so not silent.
                    Title = $"{AgentName(agent)} on {machine.Name} needs sign-in",
                    Body = count == 1 ? "1 session affected" : $"{count} sessions affected",
                    Navigate = PushNotice.SignInNavigate(sub.App, machine.Id, agent),
                    Tag = PushNotice.Tag(machine.Id, key),
                    Data = new PushNoticeData { Kind = NoticeKind.SignIn, Machine = machine.Id, Agent = agent, Sessions = count, Class = NotificationClass.NeedsYou, At = now },
                },
            });
            outbox.RemoveAll(o => o.Device == sub.Device && o.Session == key);
            outbox.Add(new Outgoing
            {
                Device = sub.Device,
                Session = key,
                Kind = NoticeKind.SignIn,
                Plain = PushNotice.Serialize(message),
                Ttl = (int)options.SignInTtl.TotalSeconds,
                Urgency = "high",
                Topic = PushNotice.Topic(machine.Id, key),
                Created = now,
                NotBefore = now,
                Grant = sub.Grant,
            });
        }
    }

    // A session gone from the host, with what is kept of it: finishedSent would otherwise keep every
    // ended session of every device for the life of the host.
    void Drop(string id)
    {
        sessions.Remove(id);
        if (grouped.Remove(id)) { groupChanged = true; }
        foreach (var k in finishedSent.Keys.Where(k => k.Session == id).ToList()) { finishedSent.Remove(k); }
    }

    // On screen now, so it sees the turn finish; unless a question notice of the session is still on
    // the device, which the finished notice replaces.
    bool Sees(string device, string session) => Watching?.Invoke(device) == true && !shownOn.ContainsKey((device, session));

    // #1190, the owner's rule: why a notice is not sent while the person uses one of their devices,
    // or null to send it. A finished turn goes to none of them, the one in use or another (#913
    // rule 4), unless it replaces a question notice still on the device, as Sees. A question (its
    // reminder too) goes, since the person may be elsewhere, unless a device in use shows its very
    // card: seen there, it goes nowhere. Its reminder still comes due, and is checked again. Other
    // kinds go: a resolved replaces what is shown, the rest need the person. What is already shown
    // stays (the owner: never push only to say it was read).
    string? InUse(Outgoing o, DateTimeOffset now)
    {
        if (Presences is null || o.Kind is not (NoticeKind.Finished or NoticeKind.Question)) { return null; }
        var active = Presences().Where(p => Active(p, now)).ToList();
        if (o.Kind == NoticeKind.Finished)
        {
            if (active.Count == 0 || shownOn.ContainsKey((o.Device, o.Session))) { return null; }
            return Why("in-use", active);
        }
        var showing = active.Where(p => p.Open == o.Session && o.Question is { } q && p.OpenQuestion == q).ToList();
        // Nor one that replaces an earlier question's notice still on the device, whose resolved it
        // took the place of: held back, that answered question would stay there.
        if (showing.Count == 0 || shownOn.TryGetValue((o.Device, o.Session), out var shown) && shown != o.Question) { return null; }
        return Why("card-on-screen", showing);

        string Why(string reason, List<DevicePresence> by) =>
            by.Any(p => p.Device == o.Device) ? reason : $"{reason}-elsewhere by={ShortId(by[0].Device)}";
    }

    // On screen, with input recent enough. An input time not given is unknown, never "just now".
    bool Active(DevicePresence p, DateTimeOffset now) => p.Visible && p.LastInput is { } at && now - at < options.ActiveFor;

    // Dedupe, as agent-ha-bridge's: a question id is notified once, for as long as the
    // session lives. Bounded, so a session that asks all day does not grow the host.
    static void Remember(Tracked t, string question)
    {
        if (!t.Notified.Add(question)) { return; }
        t.NotifiedOrder.Enqueue(question);
        while (t.NotifiedOrder.Count > 64) { t.Notified.Remove(t.NotifiedOrder.Dequeue()); }
    }

    void Enqueue(Session s, NoticeKind kind, string? question, IReadOnlyList<PushSubscriber> to, bool ended = false, bool reminder = false, DateTimeOffset? queued = null)
    {
        var now = time.GetUtcNow();
        foreach (var sub in to)
        {
            if (!MayNotify(sub) || !sub.Wants(kind, s.Id)) { continue; }
            var plain = PushNotice.Serialize(Notice(s, kind, question, sub.App, now, ended, reminder));
            var ttl = kind == NoticeKind.Finished ? options.FinishedTtl : options.QuestionTtl;
            // The latest state of a session wins: a newer notice replaces one still waiting.
            outbox.RemoveAll(o => o.Device == sub.Device && o.Session == s.Id);
            var notBefore = now;
            if (kind == NoticeKind.Finished && finishedSent.TryGetValue((sub.Device, s.Id), out var last) && last + options.FinishedCollapse > now)
            {
                notBefore = last + options.FinishedCollapse;
            }
            var item = new Outgoing
            {
                Device = sub.Device,
                Session = s.Id,
                Kind = kind,
                Question = question,
                Plain = plain,
                Ttl = (int)ttl.TotalSeconds,
                Urgency = kind == NoticeKind.Question ? "high" : "normal",
                Topic = PushNotice.Topic(machine.Id, s.Id),
                Created = now,
                NotBefore = notBefore,
                Grant = sub.Grant,
                Collapsed = notBefore > now,
                Reminder = reminder,
                Episode = reminder && sessions.TryGetValue(s.Id, out var tracked) ? tracked.Episode : 0,
                Queued = queued,
            };
            outbox.Add(item);
            if (item.Collapsed) { log($"{Timeline(item)} held=collapse until={Ms(item.NotBefore - QueuedAt(item))}"); }
        }
    }

    // The push log's timeline of one notice (#1190): what and for whom, by the start of the ids only,
    // when what it says was first seen (UTC) and how long after that the host made the notice
    // (QuestionDelay, FinishedDelay). No text of the notice, no endpoint, no full id.
    string Timeline(Outgoing o) => Timeline(o.Kind, o.Session, o.Device, QueuedAt(o), o.Created);

    static string Timeline(NoticeKind kind, string session, string device, DateTimeOffset queued, DateTimeOffset decided) =>
        $"push {kind.ToString().ToLowerInvariant()} session={ShortId(session)} device={ShortId(device)} queued={queued.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)} decided={Ms(decided - queued)}";

    static DateTimeOffset QueuedAt(Outgoing o) => o.Queued ?? o.Created;

    static string Ms(TimeSpan t) =>
        (t < TimeSpan.Zero ? "" : "+") + ((long)Math.Round(t.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture) + "ms";

    // A notice that will not go, said in the log with its timeline; true, to drop it from a RemoveAll.
    bool Dropped(Outgoing o, string why, DateTimeOffset now)
    {
        log($"{Timeline(o)} dropped={why} at={Ms(now - QueuedAt(o))}");
        return true;
    }

    // A session's or device's id cut to 8, as the rest of the log has them. The keys that stand in for
    // a session (the grouped, machine and restore notices', a sign-in's, whose account part is
    // already a hash) say what they are whole.
    static string ShortId(string id) => id.StartsWith('~') || id.StartsWith("signin:", StringComparison.Ordinal) ? id : id[..Math.Min(8, id.Length)];

    // What a reboot or a crash took (#780), once per host start: to every device that may be told,
    // as soon as the host knows (RestoreRecorder.NoticeReady). It names no question and opens the
    // app at the machine, so an older app, which shows a kind it does not know as a question, shows
    // only these words and opens nothing that could be answered.
    // Restored: the sessions restored, idle, that went mid-turn or with a question waiting
    // (RestoreRecorder.RestoredLosses), named with those offered.
    public void NotifyRestore(RestoreNotice notice, IReadOnlyList<RestoreSession>? restored = null)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            foreach (var sub in store.All)
            {
                if (!MayNotify(sub)) { continue; }
                outbox.RemoveAll(o => o.Device == sub.Device && o.Session == RestoreKey);
                outbox.Add(new Outgoing
                {
                    Device = sub.Device,
                    Session = RestoreKey,
                    Kind = NoticeKind.Restored,
                    Plain = PushNotice.Serialize(RestoreMessage(notice, sub.App, now, restored)),
                    Ttl = (int)RestoreProtocol.ShownFor.TotalSeconds,
                    Urgency = "normal",
                    Topic = PushNotice.Topic(machine.Id, RestoreKey),
                    Created = now,
                    NotBefore = now,
                    Grant = sub.Grant,
                });
            }
        }
        Signal();
    }

    // The outbox's key for the restore notice: no session id has this shape.
    const string RestoreKey = "~restore";

    internal PushMessage RestoreMessage(RestoreNotice n, string app, DateTimeOffset now, IReadOnlyList<RestoreSession>? restored = null)
    {
        var count = n.Offered.Count + (n.OfferedMore ?? 0);
        var title = n.Cause == RestoreCause.Reboot ? $"{machine.Name} restarted" : $"{machine.Name} · the host stopped";
        var lines = new List<string>();
        if (n.Restored > 0) { lines.Add(n.Restored == 1 ? "1 session was restored, idle." : $"{n.Restored} sessions were restored, idle."); }
        if (count > 0)
        {
            lines.Add(n.Restored > 0 ? (count == 1 ? "1 more went with it." : $"{count} more went with it.")
                : count == 1 ? "1 session went with it." : $"{count} sessions went with it.");
            if (n.Loops > 0) { lines.Add(n.Loops == 1 ? "1 died again soon after a restore, so it wasn't restored again." : $"{n.Loops} died again soon after a restore, so they weren't restored again."); }
        }
        // What went with them, restored or not: a turn cut short, a question nobody answered.
        var all = n.Offered.Concat(restored ?? []).ToList();
        var midTurn = all.Where(o => o.MidTurn == true).Select(Named).ToList();
        if (midTurn.Count > 0) { lines.Add($"Mid-turn: {string.Join(", ", midTurn)}."); }
        var lost = all.Where(o => o.QuestionLost == true).Select(Named).ToList();
        if (lost.Count > 0) { lines.Add($"A question went unanswered in {string.Join(", ", lost)}."); }
        if (count > 0) { lines.Add(n.Why == RestoreWhy.ReadOnly ? "They can be resumed once the machine takes launches." : "Resume them from Launch."); }
        var url = PushNotice.NavigateMachine(app, machine.Id);
        return PushNotice.Fit(new PushMessage
        {
            Notification = new PushNotification
            {
                Title = title,
                Body = string.Join("\n", lines),
                Navigate = url,
                Tag = PushNotice.Tag(machine.Id, RestoreKey),
                // #913: sessions a crash took need the person; a reboot or a restart of the host keeps today's rules.
                Data = new PushNoticeData { Kind = NoticeKind.Restored, Machine = machine.Id, Session = "", Class = n.Cause == RestoreCause.Crash ? NotificationClass.NeedsYou : null, At = now },
            },
        });

        static string Named(RestoreSession o) => PushNotice.Flatten(o.Title) is { Length: > 0 } t ? t : $"{AgentName(o.Agent)} session";
    }
    internal PushMessage Notice(Session s, NoticeKind kind, string? question, string app, DateTimeOffset now, bool ended = false, bool reminder = false)
    {
        var title = PushNotice.Flatten(s.Title);
        if (title.Length == 0) { title = $"{AgentName(s.Agent)} session"; }
        // A delegate's question says who asks; it keeps the session's tag, so the newer of the
        // two questions replaces the older on the device. Its name cleaned, after the word
        // Delegate (#263), so no name, however spelt, titles a push "Main agent asks".
        if (kind == NoticeKind.Question && s.Question?.Agent is { } asker)
        {
            title = $"{DelegateName.Titled(s.Subagents?.FirstOrDefault(a => a.Id == asker)?.Name)} asks · {title}";
        }
        var body = kind switch
        {
            NoticeKind.Question => $"{machine.Name} · {Waiting(s.Question)}\n" +
                (PushNotice.Flatten(s.Question?.Message) is { Length: > 0 } m ? m : "This session is waiting for an answer."),
            NoticeKind.Finished => $"{machine.Name} · finished\n{Preview(OwnResponse(s))}",
            _ => $"{machine.Name} · {(ended ? "session ended" : "no longer waiting")}",
        };
        return PushNotice.Fit(new PushMessage
        {
            Notification = new PushNotification
            {
                Title = title,
                Body = body,
                Navigate = PushNotice.Navigate(app, machine.Id, s.Id, kind == NoticeKind.Finished ? null : question),
                Tag = PushNotice.Tag(machine.Id, s.Id),
                // Done is silent on every device (#913, the owner's B): the host says so itself, so
                // a client that predates data.class or ignores it still plays nothing.
                Silent = kind is NoticeKind.Resolved or NoticeKind.Finished ? true : null,
                Data = new PushNoticeData
                {
                    Kind = kind, Machine = machine.Id, Session = s.Id, Question = kind == NoticeKind.Finished ? null : question,
                    Class = kind switch { NoticeKind.Question => NotificationClass.NeedsYou, NoticeKind.Finished => NotificationClass.Done, _ => null },
                    Reminder = reminder ? true : null,
                    At = now,
                },
            },
        });
    }

    // The first part of the response, as agent-ha-bridge's response notification previews
    // it. The full text is in the app.
    static string Preview(string? response)
    {
        var flat = PushNotice.Flatten(response);
        if (flat.Length <= PushNotice.PreviewChars) { return flat; }
        var end = PushNotice.PreviewChars;
        if (char.IsHighSurrogate(flat[end - 1])) { end--; }
        return flat[..end].TrimEnd() + "…";
    }

    static string AgentName(AgentKind a) => a switch
    {
        AgentKind.Copilot => "Copilot",
        AgentKind.Claude => "Claude",
        AgentKind.Codex => "Codex",
        _ => "Agent",
    };

    // A prompt only the machine can answer says so on the lock screen, so the person goes to
    // the machine rather than opening the app to find nothing to press.
    static string Waiting(Question? q) => q switch
    {
        { AnswerAtMachine: true } => "waiting at the machine",
        { Kind: QuestionKind.Approval } => "waiting for your approval",
        _ => "waiting on you",
    };

    public async ValueTask DisposeAsync()
    {
        source.Changed -= OnChanged;
        if (stop is not null)
        {
            await stop.CancelAsync();
            try { await loop; } catch (OperationCanceledException) { }
            stop.Dispose();
        }
    }
}

// The grouped notice's words (#913 rule 3), in one place for Creative (6690989275). #913's example
// names each machine ("3 sessions need you: Laptop (2), Desk (1)"); a host knows only its own, so
// its group names it once. No agent text (#263), and nothing to answer from the notice (#253).
static class PushFailuresWords
{
    public const string Title = "Messages not delivered";
    // The machine first, after the same " · " as a single notice's first line.
    public static string Body(int count, string machine) => count == 1 ? $"{machine} · 1 message not delivered" : $"{machine} · {count} messages not delivered";
}

static class PushGroupWords
{
    // The same for the group, its silent changes and its withdrawal: a change never re-titles it.
    public const string Title = "Needs you";
    // The machine first, after the same " · " as a single notice's first line.
    public static string Body(int count, string machine) => count == 1 ? $"{machine} · 1 session waiting on you" : $"{machine} · {count} sessions waiting on you";
    // The withdrawal, which a client may show for a moment as it replaces the group.
    public static string WithdrawnBody(string machine) => $"{machine} · no longer waiting";
}
