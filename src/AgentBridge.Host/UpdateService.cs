using System.Text.Json;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// update.* (docs/protocol/v1-update.md, #51): another of the person's devices sees this machine's
// updates and asks for a check, or for the latest release to be installed now. The Windows app
// beside this host does the work, as it does its automatic updates (AutoUpdater, with the same
// idle rules: it installs once no session has a turn running or a question waiting); the host
// carries what the app reports (host.update.report) to the devices, and their presses to the app
// (HostStatus.UpdateAsks), and decides who may press:
//   * a device through the relay only: never this machine's pipe, which agents, the MCP server
//     and the Home Assistant connector reach (an app here updates from its own Settings);
//   * a device the relay lists as the PWA or the Windows app, never a machine, which is where an
//     agent acts. The relay's kind is what a device says it is, so something holding the
//     account's token could claim "pwa"; what it could then do is what the app does unasked
//     anyway: install the release from this machine's own feed once no session is busy;
//   * never on a read-only machine (delivery.readOnly, or agent-ha-bridge running), which serves
//     no update.* at all, as #112 withdrew Home Assistant's Install there.
// Refusing while another profile runs from the same installation is the app's to decide (it
// knows the package's processes), and comes back as the outcome.
//
// Update now (#1159, docs/protocol/v1-update.md): update.install carrying { now: SignedCommand },
// an Install that skips the app's wait for a quiet machine. Its press passes the same signed-
// command gate as manage.* (ManageService.Gate, SignedPress), needs permissions.remoteManage on, is
// recorded durably before the app is asked (UpdateNowRecord), and is answered confirm, asking the
// app nothing, when the machine is busier than the person confirmed. busy is the host's own view of
// its sessions. Leaving is DepartAsync, the host's half of the app-only departure step #870 owns:
// it takes #805's lease as purpose Update without another session-activity check, announces,
// and commits with Update now's own allowance or a slot of the shared
// cap spent under ManageService's lock. The app calls it over the pipe (host.update.depart), the
// departure step #870's lane owns, wired here minimally to the design's contract.
public sealed class UpdateService
{
    // The relay's kinds for a person's device.
    static readonly HashSet<string> PersonKinds = new(["pwa", "app"], StringComparer.Ordinal);
    static readonly SignedPress.Words NowWords = new("update a machine now", "an Update now press");
    // The rate limiter's name for Update now: a kind of its own, so Install stays usable.
    const string NowKind = "now";
    public static readonly TimeSpan AskKept = UpdateProtocol.Lapses;
    public const int MaxAsks = 8;
    // Each device may have this many presses of each kind taken in RateWindow; extra Checks use
    // the last report, and extra Installs say when to try again. A new ask makes the app ask the feed (or answer
    // from a check a minute old) and an Install look at the machine's processes again.
    public const int RateLimit = 3;
    public static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(10);
    // Devices remembered for the limit and for the log; the oldest is let go past this.
    internal int DevicesKept { get; init; } = 64;
    public const string Full = "this machine has too many presses waiting for its app already; try again in a few minutes";
    public const string NoApp = $"the {Product.App} is not running on this machine, and it is what installs updates";
    public const string ThroughTheRelay = "updates are asked for from another device, through the relay; on this machine, use the app's Settings";

    readonly Action<string> log;
    readonly TimeProvider time;
    readonly object gate = new();
    readonly List<UpdateAsk> asks = [];
    // Presses taken, by request, for AskKept: one sent again after the app took it is the same
    // press, not a new one.
    readonly Dictionary<string, DateTimeOffset> taken = new(StringComparer.Ordinal);
    // Each device's presses taken in RateWindow, by kind, and when each device's refusal was last
    // logged.
    readonly Dictionary<(string Peer, string Kind), Queue<DateTimeOffset>> pressed = [];
    readonly Dictionary<string, DateTimeOffset> refusalLogged = new(StringComparer.Ordinal);
    readonly Dictionary<IProtocolChannel, Subscriber> subscribers = [];
    Func<IReadOnlyList<PresenceEntry>>? presence;
    IProtocolChannel? app;
    UpdateState? reported;
    // Whether the app reporting says it carries Update now (UpdateReport.CarriesUpdateNow).
    bool carries;
    long version;
    // Update now: whether one is leaving now, and the busy last pushed for a session's change, with
    // when. The presses themselves are in the durable record (UpdateNowRecord).
    UpdateNowParts? now;
    UpdateNowRecord? record;
    int departing;
    string? busySent;
    // The status line last logged (#8408), so the log has one line per change.
    readonly StatusSaid statusSaid = new();
    bool busyPushPending;
    DateTimeOffset busyPushedAt;

    sealed record NowPress(SignedPress Signed, string Release, bool Batch, bool Unchecked);
    readonly SemaphoreSlim policyTurn = new(1, 1);
    HaltPolicySnapshot policy = new(null, null, false);

    public UpdateService(string hostVersion, Action<string>? log = null, TimeProvider? time = null)
    {
        HostVersion = hostVersion;
        this.log = log ?? (_ => { });
        this.time = time ?? TimeProvider.System;
    }

    public string HostVersion { get; }
    internal MachineHealth RosterHealth(DateTimeOffset observedAt)
    {
        lock (gate)
        {
            var state = app is { IsOpen: true } ? reported : null;
            var update = state is null ? null
                : state.Phase is UpdatePhase.Downloading or UpdatePhase.Waiting or UpdatePhase.Installing ? "pending"
                : state.Last?.Outcome == UpdateOutcome.Failed ? "failed"
                : state.Available is not null ? "pending"
                : state.CheckedAt is not null || state.Last?.Outcome is UpdateOutcome.Current or UpdateOutcome.Updated ? "current" : null;
            return new(MachineHealth.IsVersion(HostVersion) ? new(HostVersion, observedAt) : null,
                update is not null ? new(update, observedAt) : null);
        }
    }
    // Why this machine acts on nothing from another device now, or null: hello's readOnly.
    public Func<string?> ReadOnly { get; init; } = () => null;
    // The same, perhaps a moment old (SharedAgentHaBridgeProbe), for what hello offers only:
    // everything that acts on an update asks ReadOnly. ReadOnly where not set.
    public Func<string?>? OfferedReadOnly { get; init; }
    internal Func<CancellationToken, Task<HaltPolicySnapshot>> ReadHaltPolicy { get; init; } =
        _ => Task.FromResult(new HaltPolicySnapshot(null, null, false));
    // #8418: tells the person's other devices once when a switch to a new release didn't take.
    public UpdateSwitchNotice? SwitchNotice { get; init; }
    // Raised when the asks change, so the host's status (which the app follows) is sent again.
    public event Action? AsksChanged;

    // Update now's parts (ManageComposition.UpdateNow): without them this host offers none, and a
    // press with now is refused unavailable.
    public UpdateNowParts? Now
    {
        get => now;
        init
        {
            now = value;
            if (value is null) { return; }
            record = new UpdateNowRecord(value.Folder, time.GetUtcNow(), log);
            foreach (var entry in record.Pending)
            {
                if (entry.Command is not { } command
                    || value.Manage.Reverify(command, UpdateProtocol.NowAction, entry.By) is not { } signed
                    || signed.Request != entry.Request
                    || UpdateNowRules.Read(signed.Body).Args is not { } args)
                {
                    log("update now: a retained dispatch did not verify and was not handed to the app");
                    continue;
                }
                asks.Add(new UpdateAsk(entry.Request, UpdateAskKind.Install, entry.By, signed.IssuedAt,
                    new UpdateNowAsk(args.Release!, args.Accept, signed.IssuedAt + UpdateProtocol.NowLife)));
            }
            value.Sessions.Changed += (_, _) => SessionsChanged();
        }
    }

    // How long the departure waits for the quiet lease each time, and how many times it tries
    // (about a minute in all, docs/protocol/v1-update.md, Going, step 3).
    internal TimeSpan DepartWait { get; init; } = TimeSpan.FromSeconds(10);
    internal int DepartTries { get; init; } = 6;
    // How long a departure waits for a policy renewal already due again (#6516), within the app's
    // three minutes for host.update.depart.
    internal TimeSpan PolicyWait { get; init; } = TimeSpan.FromMinutes(2);
    // The whole departure before its commit (#6516): well inside the app's 3 minutes, so a commit
    // never lands after the app has stopped waiting and called the press refused.
    internal TimeSpan DepartBound { get; init; } = TimeSpan.FromSeconds(150);
    // The host's lifetime: the only thing that ends a policy renewal it runs (#6516).
    internal CancellationToken Stopping { get; init; }
    // For tests: runs just before the departure's commit, the press and its restart slot already
    // recorded spent, where a host that stops (a crash) leaves both spent and nothing departed.
    internal Action? BeforeCommit { get; set; }
    // busy is sent again for a session's change at most this often.
    public static readonly TimeSpan BusyEvery = TimeSpan.FromSeconds(2);

    public void Attach(RelayClient? relay) => Volatile.Write(ref presence, relay is null ? null : () => relay.Presence);

    // For tests: who the relay says is connected.
    internal void AttachPresence(Func<IReadOnlyList<PresenceEntry>>? devices) => Volatile.Write(ref presence, devices);

    // hello's update: through the relay, on a machine that is not read-only.
    public bool Offered(IProtocolChannel channel) => channel is SecureChannel && (OfferedReadOnly ?? ReadOnly)() is null;

    // The presses waiting for the app. None on a machine that has become read-only since they
    // were taken: they are let go, not handed to the app. ReadOnly is uncached (it scans for
    // agent-ha-bridge) and every status reads Asks, so it is asked only when a press is waiting.
    public IReadOnlyList<UpdateAsk> Asks
    {
        get
        {
            lock (gate)
            {
                Prune();
                if (asks.Count == 0) { return []; }
            }
            var readOnly = ReadOnly() is not null;
            lock (gate)
            {
                Prune();
                if (readOnly)
                {
                    // Retry unsaved cancellations on the next read without breaking host status.
                    asks.RemoveAll(a => a.Now is null || record?.Take(a.Request, cancel: true) != false);
                    return [];
                }
                return [.. asks.Where(a => a.Now is null || Volatile.Read(ref carries))];
            }
        }
    }

    public UpdateState State()
    {
        UpdateState state;
        long at;
        lock (gate) { (state, at) = (StateLocked(), version); }
        return Decorate(state, at);
    }

    UpdateState StateLocked()
    {
        if (app is not null && reported is { } r) { return r; }
        // No app: what this host knows, and how the last update the app reported ended.
        return new UpdateState { Current = HostVersion, Installer = false, Unavailable = NoApp, Last = reported?.Last };
    }

    // Outside the gate: what this host adds to the app's state for Update now, from its own view.
    // canUpdateNow with busy, or, with an update ready, why not. Read-only here is the answer hello
    // offers from (perhaps a moment old); a press reads it afresh.
    // at is the version the state was read at, so a stale read never logs over a newer one.
    UpdateState Decorate(UpdateState s, long at) => Stamp(DecorateNow(s), at);

    UpdateState DecorateNow(UpdateState s)
    {
        if (now is not { } parts) { return s; }
        var (why, at) = WhyNot(s, parts, OfferedReadOnly ?? ReadOnly);
        if (why is null) { return s with { CanUpdateNow = true, Busy = Busy(parts).Shown() }; }
        return s.Available is null ? s : s with { UpdateNowWhy = why, UpdateNowAt = at };
    }

    // #8408: the one status line every device shows, worded here; logged whenever its text changes.
    UpdateState Stamp(UpdateState s, long at)
    {
        // The wording is optional: a failure to word it is logged and never fails a read, push or report.
        // Worded under the log's lock: the clock is read in turn, so two reads of one version straddling a deadline log in time order.
        UpdateStatusLine? status = null;
        try { statusSaid.Say(at, () => { status = UpdateStatus.From(s with { Status = null }, time.GetUtcNow(), TimeZoneInfo.Local); return (status?.Text, Logged(status, s)); }, log); }
        catch (Exception e)
        {
            log($"[update-status] could not be worded ({e.GetType().Name})");
            return s with { Status = null };
        }
        return s with { Status = status };
    }

    // host.log keeps a status line's kind and the state's tokens, never its text: that can name sessions, so carry prompt text.
    static string? Logged(UpdateStatusLine? status, UpdateState s)
    {
        if (status is null) { return null; }
        var line = new System.Text.StringBuilder($"{status.Kind} phase={s.Phase}");
        if (s.Current is { } current) { line.Append($" running={current}"); }
        if (s.Available is { } next) { line.Append($" next={next}"); }
        if (status.Kind == UpdateStatusKind.Downloading && s.Progress is { } progress) { line.Append($" progress={progress}"); }
        if (s.WaitingCode is { } waiting) { line.Append($" waiting={waiting}"); }
        if (s.Last is { } last) { line.Append($" last={last.Outcome}"); if (last.Code is { } code) { line.Append($" code={code}"); } }
        return line.ToString();
    }

    // The status line last logged and its state version. Compare and log are one step; a line from an older version is dropped,
    // so racing reads never log A, B, A. It's forgotten while there is none, so the same text after a gap is logged again.
    internal sealed class StatusSaid
    {
        readonly Lock turn = new();
        long at = long.MinValue;
        string? text;

        public void Say(long at, string? text, Action<string> log) => Say(at, () => text, log);

        public void Say(long at, Func<string?> word, Action<string> log) => Say(at, () => { var t = word(); return (t, t); }, log);

        // Judged on the line's text, which devices see; only its record is logged (40% and 50% can share one).
        public void Say(long at, Func<(string? Text, string? Logged)> word, Action<string> log)
        {
            lock (turn)
            {
                var (text, logged) = word();
                if (at < this.at) { return; }
                this.at = at;
                if (text == this.text) { return; }
                this.text = text;
                if (logged is not null) { log($"[update-status] {logged}"); }
            }
        }
    }

    // Why Update now can't be pressed now, as UpdateNowWhy's code (each the same word as the press's
    // refusal code), or null when it can: the switch on, the machine not read-only, the app running,
    // installed and new enough, no agent sign-in under way, no other Update now downloading or
    // leaving. No restart slot is needed: updates are taken as often as they are offered (owner, Dec 14 15:09).
    (string? Why, DateTimeOffset? At) WhyNot(UpdateState s, UpdateNowParts parts, Func<string?> readOnly)
    {
        if (!parts.Manage.RemoteManageOn) { return (UpdateNowWhy.Disabled, null); }
        if (readOnly() is not null) { return (UpdateNowWhy.ReadOnly, null); }
        if (!s.Installer) { return (UpdateNowWhy.Unavailable, null); }
        if (!Volatile.Read(ref carries)) { return (UpdateNowWhy.OldApp, null); }
        if (parts.Manage.SignInPending) { return (UpdateNowWhy.SignIn, null); }
        return UnderWay(s) ? (UpdateNowWhy.Busy, null) : (null, null);
    }

    // Another Update now downloading or leaving: one the app has not taken yet, one it carries out
    // and is not waiting with (a press waiting for a quiet moment, or held for a usage check, is
    // replaced by a new one, decision 3), or the departure itself.
    bool UnderWay(UpdateState s)
    {
        if (Volatile.Read(ref departing) == 1) { return true; }
        if (Carrying(s)) { return true; }
        lock (gate)
        {
            Prune();
            return asks.Any(a => a.Now is not null);
        }
    }

    // The app carrying out an Update now it has taken, by what it reports.
    static bool Carrying(UpdateState s) => s.RequestNow && s.Phase is UpdatePhase.Checking or UpdatePhase.Downloading or UpdatePhase.Installing;

    static UpdateBusyView Busy(UpdateNowParts parts) => UpdateBusyView.Of(parts.Sessions.Snapshot(), parts.Sessions.Held is not null);

    // A session changed: busy is sent again if it is not what was last sent, at most every BusyEvery.
    void SessionsChanged()
    {
        TimeSpan wait;
        lock (gate)
        {
            if (subscribers.Count == 0 || busyPushPending) { return; }
            busyPushPending = true;
            wait = busyPushedAt + BusyEvery - time.GetUtcNow();
        }
        if (wait <= TimeSpan.Zero) { BusyPush(); return; }
        _ = Task.Delay(wait, time).ContinueWith(_ => BusyPush(), TaskScheduler.Default);
    }

    void BusyPush()
    {
        string busy;
        try { busy = JsonSerializer.Serialize(State().Busy, ProtocolJson.Options); }
        catch (Exception e)
        {
            // Never left pending: a look at the state that fails once must not stop every later
            // push of busy. Nor thrown into the session source that raised the change.
            lock (gate) { busyPushPending = false; }
            log($"update now: busy could not be read for subscribers ({e.GetType().Name})");
            return;
        }
        lock (gate)
        {
            busyPushPending = false;
            busyPushedAt = time.GetUtcNow();
            if (busy == busySent) { return; }
            busySent = busy;
            version++;
        }
        Push();
    }

    // host.update.report, from the app on this machine's pipe (LocalApi lets nothing else send it).
    public object Report(IProtocolChannel channel, UpdateReport report)
    {
        var took = false;
        UpdateState observed;
        lock (gate)
        {
            if (app != channel)
            {
                app = channel;
                _ = channel.Closed.ContinueWith(_ => Gone(channel), TaskScheduler.Default);
            }
            reported = UpdateProtocol.Fit(report.State);
            // An app's successful restart/check alone does not establish a converged installation.
            var appRelease = UpdateVersions.Identity(reported.Current);
            var hostRelease = UpdateVersions.Identity(HostVersion);
            if (reported.Installer && reported.Current is { Length: > 0 } appVersion
                && appRelease is not null && hostRelease is not null
                && !string.Equals(appRelease, hostRelease, StringComparison.OrdinalIgnoreCase)
                && reported.Last is { Outcome: UpdateOutcome.Updated or UpdateOutcome.Current } last)
            {
                reported = reported with
                {
                    Last = last with
                    {
                        Outcome = UpdateOutcome.Failed,
                        Code = "version-skew",
                        Step = "host-version",
                        Reason = $"the app is on {appVersion} but the host is on {HostVersion}; the update has not converged",
                    },
                };
            }
            if (reported.Back is { } back && (back.To != HostVersion || back.To != reported.Current))
            {
                reported = reported with { Back = null };
            }
            took = !carries && report.CarriesUpdateNow && asks.Any(a => a.Now is not null);
            Volatile.Write(ref carries, report.CarriesUpdateNow);
            foreach (var request in report.Taken ?? [])
            {
                if (!asks.Any(a => a.Request == request)) { continue; }
                if (record?.Take(request) == false)
                {
                    throw new InvalidOperationException("this machine could not record the app taking an Update now dispatch");
                }
                asks.RemoveAll(a => a.Request == request);
                took = true;
                this.taken[request] = time.GetUtcNow();
            }
            version++;
            observed = reported;
        }
        SwitchNotice?.Observe(observed);
        if (took) { AsksChanged?.Invoke(); }
        SayStatus();
        Push();
        return new { ok = true };
    }

    void Gone(IProtocolChannel channel)
    {
        lock (gate)
        {
            if (app != channel) { return; }
            app = null;
            Volatile.Write(ref carries, false);
            version++;
        }
        SayStatus();
        Push();
    }

    // Logs the status line on change even with no device listening; never fails what changed it.
    void SayStatus()
    {
        try { _ = State(); }
        catch (Exception e) { log($"[update-status] could not be worded ({e.GetType().Name})"); }
    }

    public Task<object?> HandleAsync(IProtocolChannel channel, string op, JsonElement data)
    {
        // Through the relay only, and only where the machine acts on other devices at all: a
        // read-only one serves no update.*, reading included, as hello offers none.
        if (channel is not SecureChannel secure) { throw new InvalidOperationException(ThroughTheRelay); }
        if (ReadOnly() is { } readOnly) { throw new InvalidOperationException($"this machine is read-only for other devices: {readOnly}"); }
        return op switch
        {
            UpdateProtocol.Get => Task.FromResult<object?>(State()),
            UpdateProtocol.Subscribe => Task.FromResult<object?>(Subscribe(channel)),
            UpdateProtocol.Check => AskAsync(secure.PeerId, UpdateAskKind.Check, data),
            UpdateProtocol.Install => AskAsync(secure.PeerId, UpdateAskKind.Install, data),
            _ => Task.FromResult<object?>(null),
        };
    }

    async Task<object?> AskAsync(string peer, UpdateAskKind kind, JsonElement data)
    {
        UpdateCommand? command = null;
        try { command = data.ValueKind == JsonValueKind.Object ? data.Deserialize<UpdateCommand>(ProtocolJson.Options) : null; }
        catch (JsonException) { }
        var name = kind == UpdateAskKind.Install ? UpdateProtocol.Install : UpdateProtocol.Check;
        if (kind == UpdateAskKind.Install && command?.Now is { } signed) { return await AskNowAsync(peer, command, signed); }
        if (!UpdateProtocol.IsRequest(command?.Request)) { throw new ArgumentException($"{name} needs a request (a UUID)"); }
        var request = Guid.Parse(command!.Request!).ToString();
        var who = Volatile.Read(ref presence) is { } devices ? devices().FirstOrDefault(d => d.Id == peer) : null;
        if (who is null) { return Refused(peer, name, "the device asking is not connected to the relay now"); }
        if (!PersonKinds.Contains(who.Kind)) { return Refused(peer, name, "only a person's phone, browser or Windows app can ask a machine to update"); }
        var by = $"{who.Kind} {peer[..8]}";
        bool added;
        UpdateState state;
        long at = 0;
        string? tooMany = null;
        DateTimeOffset? retryAt = null;
        lock (gate)
        {
            Prune();
            if (app is null || reported is null) { return Refused(peer, name, NoApp); }
            if (!reported.Installer) { return Refused(peer, name, reported.Unavailable ?? "this copy of the app was not installed by its updater, so it cannot update"); }
            // A resend of the same press is the same ask, whether or not the app has taken it.
            added = asks.All(a => a.Request != request) && !taken.ContainsKey(request);
            // A Check past the guard uses the app's last report, even with a full queue.
            if (added && kind == UpdateAskKind.Check && Limited(peer, kind.ToString()) is not null)
            {
                added = false;
            }
            // Full: refused, rather than letting go of a press already answered "accepted".
            else if (added && asks.Count >= MaxAsks)
            {
                tooMany = Full;
                added = false;
            }
            else if (added && Limited(peer, kind.ToString()) is { } again)
            {
                retryAt = again;
                tooMany = $"too many presses of {(kind == UpdateAskKind.Install ? "Install" : "Check")} from this device just now; try again {AgainIn(again)}";
                added = false;
            }
            else if (added)
            {
                var now = time.GetUtcNow();
                asks.Add(new UpdateAsk(request, kind, by, now));
                pressed[(peer, kind.ToString())].Enqueue(now);
            }
            state = StateLocked();
            at = version;
        }
        if (tooMany is not null)
        {
            return Refused(peer, name, tooMany) with { Code = retryAt is null ? null : ManageReason.RateLimited, RetryAt = retryAt };
        }
        if (added)
        {
            log($"update {(kind == UpdateAskKind.Install ? "install" : "check")} asked for by {by}");
            AsksChanged?.Invoke();
        }
        return new UpdateCommandResult(UpdateAck.Accepted) { State = Decorate(state, at) };
    }

    UpdateCommandResult Refused(string peer, string op, string why)
    {
        // At most one line a minute for each device: a device pressing over and over fills no log.
        bool say;
        lock (gate)
        {
            var now = time.GetUtcNow();
            say = !refusalLogged.TryGetValue(peer, out var at) || now - at >= TimeSpan.FromMinutes(1);
            if (say)
            {
                if (!refusalLogged.ContainsKey(peer))
                {
                    while (refusalLogged.Count >= DevicesKept) { refusalLogged.Remove(refusalLogged.MinBy(p => p.Value).Key); }
                }
                refusalLogged[peer] = now;
            }
        }
        if (say) { log($"{op} refused from {peer[..Math.Min(8, peer.Length)]}: {why}"); }
        return new UpdateCommandResult(UpdateAck.Refused, why) { State = State() };
    }

    UpdateCommandResult RefusedNow(string peer, string code, string why) => Refused(peer, $"{UpdateProtocol.Install} now", why) with { Code = code };

    // An Update now press (docs/protocol/v1-update.md, "The press" and "What still refuses"): the
    // request only inside the signed command; the shared signed-command gate; a request this host
    // has recorded gets that press's answer and is never acted on again; the command's lifetime;
    // Update now's own rate limit; then, recorded before anything else, its args, the switch, the
    // app, a sign-in, another Update now, the restart slots, the release shown, and what is busy
    // against what the person confirmed. Only then is the app asked.
    internal async Task<UpdateCommandResult> AskNowAsync(string peer, UpdateCommand command, SignedCommand signed)
    {
        if (now is not { } parts || record is null) { return RefusedNow(peer, ManageReason.Unavailable, "this machine's host does not offer Update now"); }
        // A client never sends both (security review, Low): one that did is caught here, rather than
        // turned into a plain Install by a host that doesn't know now.
        if (command.Request is not null) { return RefusedNow(peer, ManageReason.BadArgs, "an Update now carries its request only inside the signed command"); }
        var check = parts.Manage.Gate(peer, signed, UpdateProtocol.NowAction, NowWords);
        if (check.Press is not { } press) { return RefusedNow(peer, check.Code!, check.Detail!); }
        var at = time.GetUtcNow();
        UpdateNowRecord.Entry? known;
        bool knows;
        lock (gate) { (known, knows) = (record.Find(press.Request, at), record.Knows(press.IssuedAt)); }
        if (known is not null) { return Again(peer, known); }
        if (!knows)
        {
            return RefusedNow(peer, ManageReason.Changed, "this machine could not read its record of presses, so one signed before now is not acted on; press again");
        }
        if (SignedPress.Lifetime(press.Body, at, NowWords) is { } lapsed) { return RefusedNow(peer, lapsed.Code, lapsed.Detail); }
        DateTimeOffset? again;
        lock (gate)
        {
            known = record.Find(press.Request, at);
            again = known is null ? Limited(peer, NowKind) : null;
            if (known is null && again is null)
            {
                pressed[(peer, NowKind)].Enqueue(at);
                // Written through before anything else, so the press is never acted on twice, even by a
                // host that has restarted since.
                knows = record.Add(new UpdateNowRecord.Entry(press.Request, press.IssuedAt, press.By), at);
            }
        }
        if (known is not null) { return Again(peer, known); }
        if (again is { } retryAt)
        {
            return RefusedNow(peer, ManageReason.RateLimited, $"too many presses of Update now from this device just now; try again {AgainIn(retryAt)}") with { RetryAt = retryAt };
        }
        if (!knows) { return RefusedNow(peer, ManageReason.Unavailable, "this machine could not record the press, so it was not acted on"); }
        var result = await DecideNowAsync(peer, parts, press, signed);
        lock (gate) { record.Answer(press.Request, result.Outcome.ToString().ToLowerInvariant(), result.Code, result.Reason); }
        return result;
    }

    // A press recorded already is the same press and is never acted on again. One this host is still
    // deciding is refused busy, and one a host before this one was deciding when it stopped is
    // refused changed; any other gets the answer it had.
    UpdateCommandResult Again(string peer, UpdateNowRecord.Entry e)
    {
        if (e.Outcome is null)
        {
            return record!.Earlier(e.Request)
                ? RefusedNow(peer, ManageReason.Changed, "this press was being handled when the bridge here restarted, and is not acted on again; press again")
                : RefusedNow(peer, ManageReason.Busy, "this press is already being handled");
        }
        return new(Enum.TryParse<UpdateAck>(e.Outcome, ignoreCase: true, out var outcome) ? outcome : UpdateAck.Refused, e.Reason) { Code = e.Code, State = State() };
    }

    async Task<UpdateCommandResult> DecideNowAsync(string peer, UpdateNowParts parts, SignedPress press, SignedCommand signed)
    {
        var (args, problem) = UpdateNowRules.Read(press.Body);
        if (args is null) { return RefusedNow(peer, ManageReason.BadArgs, problem!); }
        UpdateState state;
        lock (gate) { state = StateLocked(); }
        // Each the same word as updateNowWhy, read afresh: read-only by the acting answer.
        var (why, _) = WhyNot(state, parts, ReadOnly);
        if (why is not null)
        {
            return RefusedNow(peer, why, why switch
            {
                UpdateNowWhy.Disabled => "managing this machine from other devices is turned off here (permissions.remoteManage)",
                UpdateNowWhy.ReadOnly => "this machine is read-only for other devices",
                UpdateNowWhy.Unavailable => state.Unavailable ?? NoApp,
                UpdateNowWhy.OldApp => "the app on this machine is too old to carry out Update now; Install still works",
                UpdateNowWhy.SignIn => "an agent sign-in is under way on this machine, and a restart would cancel it",
                _ => "another Update now is already under way on this machine",
            });
        }
        if (state.Available != args.Release)
        {
            return RefusedNow(peer, UpdateCode.ReleaseChanged, "the release offered here is no longer the one the person was shown");
        }
        var protection = await RefreshPolicyAsync();
        if (PolicyCode(protection, args.Release!, args.Batch == true, args.Unchecked == true) is { } blocked)
        {
            return RefusedNow(peer, blocked, blocked == "halted" ? "this release has been halted" : "bad-release protection is stale or unreadable");
        }
        // Consent is checked before acceptance. Within its 15 minutes, later activity must not
        // turn this press into a wait for a quiet moment.
        if (Busy(parts).CoveredBy(args.Accept) != UpdateBusyView.Cover.Covered)
        {
            log($"update now from {press.By}: more is busy than the person confirmed; asked to confirm again");
            return new UpdateCommandResult(UpdateAck.Confirm, "more is busy here than the confirmation covered") { State = State() };
        }
        var until = press.IssuedAt + UpdateProtocol.NowLife;
        string? refused = null;
        var refusalCode = ManageReason.Busy;
        lock (gate)
        {
            Prune();
            // Again with the ask added in the same breath: two presses passing WhyNot together are
            // never both handed to the app.
            if (asks.Count >= MaxAsks) { refused = Full; }
            else if (Volatile.Read(ref departing) == 1 || asks.Any(a => a.Now is not null) || Carrying(StateLocked())) { refused = "another Update now is already under way on this machine"; }
            else
            {
                // The command is kept so its departure can be verified again after a restart.
                if (!record!.Answer(press.Request, "accepted", null, null, signed))
                {
                    refused = "this machine could not record acceptance, so the app was not asked";
                    refusalCode = ManageReason.Unavailable;
                }
                else
                {
                    asks.Add(new UpdateAsk(press.Request, UpdateAskKind.Install, press.By, time.GetUtcNow(),
                        new UpdateNowAsk(args.Release!, args.Accept, until)));
                }
            }
        }
        if (refused is not null) { return RefusedNow(peer, refusalCode, refused); }
        if (NotChecked(protection) is { } notChecked)
        {
            log($"update now: Bad-release protection could not be checked on this machine ({notChecked}); {press.By} pressed Update now through the warning");
        }
        log($"update now asked for by {press.By}{(press.Name.Length > 0 ? $" \"{press.Name}\"" : "")} for {args.Release}");
        AsksChanged?.Invoke();
        return new UpdateCommandResult(UpdateAck.Accepted) { State = State() };
    }

    // The host's half of an Update now's departure (docs/protocol/v1-update.md, Going, step 3): the
    // app-only op host.update.depart ({ request }, DepartForAppAsync) calls it once the download
    // is checked; #870's lane owns that step's contract, wired here minimally to the design's. The press must be one this host, or one before it,
    // verified and handed to the app (its signed command, from UpdateNowRecord, verified again),
    // not gone already nor replaced by a newer press. #805's lease is taken as purpose Update, with the person's
    // press (so it may announce the old way, Legacy, as a remote restart does), waiting DepartWait,
    // up to DepartTries times while an answer, reply or stop is typed or delivered, never cutting
    // one; then, with the lease held, checks for quiet before announcing and committing only
    // past its 15-minute consent window; the Update purpose's
    // registered conditions are read again; and the commit spends Update now's own slot or a shared
    // one under ManageService's lock. A busy machine past the consent window returns waiting;
    // other failures return refused. The lease adds no idle test.
    (string Request, string Transition)? departed;

    public async Task<UpdateDeparture> DepartAsync(string request, CancellationToken cancellationToken = default, bool keepRunning = false)
    {
        if (now is not { } parts || record is null) { return UpdateDeparture.Refused(ManageReason.Unavailable); }
        if (!UpdateProtocol.IsRequest(request)) { return UpdateDeparture.Refused(ManageReason.BadArgs); }
        request = Guid.Parse(request).ToString();
        // One departure at a time, taken before the record is read, so a press refused or gone by
        // the time a second call for it gets here is seen done.
        if (Interlocked.Exchange(ref departing, 1) == 1) { return UpdateDeparture.Refused(ManageReason.Busy); }
        UpdateDeparture result;
        try
        {
            // Committed by this host, whose departure is still under way, its answer lost (the app
            // restarted): the same answer, never a second departure. A host since restarted has
            // neither, and answers changed below.
            if (departed is { } d && d.Request == request && parts.Lifecycle.Departure.State != DepartureState.None)
            {
                return UpdateDeparture.Committed(d.Transition);
            }
            UpdateNowRecord.Entry? entry;
            lock (gate) { entry = record.Find(request, time.GetUtcNow()); }
            if (entry is not { Outcome: "accepted", Command: { } command, Done: false }
                || parts.Manage.Reverify(command, UpdateProtocol.NowAction, entry.By) is not { } signed
                || signed.Request != request
                || UpdateNowRules.Read(signed.Body).Args is not { } args)
            {
                return UpdateDeparture.Refused(ManageReason.Changed);
            }
            Changed();
            // Spent on disk before the lease is even asked for: whatever this attempt comes to, a
            // host that restarts or crashes from here on finds the press spent, so it never departs
            // twice, and one whose spending can't be recorded departs with nothing. Only a press
            // sent back to waiting is given back, and if that can't be recorded it stays spent
            // (the update is offered again for a new press).
            if (!record.Consume(request)) { return UpdateDeparture.Refused(ManageReason.Unavailable); }
            // Everything before the commit ends by DepartBound, well inside the app's wait for this
            // answer (#6516): never a commit the app has stopped waiting for.
            using var deadline = new CancellationTokenSource(DepartBound, time);
            using var leave = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try { result = await LeaveAsync(parts, new NowPress(signed, args.Release!, args.Batch == true, args.Unchecked == true), leave.Token, keepRunning); }
            catch (OperationCanceledException) when (leave.IsCancellationRequested) { result = UpdateDeparture.Refused(ManageReason.Cancelled); }
            // Cancelled before the commit, thrown or answered (only Committed has committed): the
            // accepted press is kept for the next departure, as one sent back to waiting is. The
            // caller's own cancellation is still thrown; the bound's sends the press back to wait.
            if (result is { Outcome: UpdateDepartureOutcome.Refused, Code: ManageReason.Cancelled } && leave.IsCancellationRequested)
            {
                if (cancellationToken.IsCancellationRequested) { record.Restore(request); cancellationToken.ThrowIfCancellationRequested(); }
                result = UpdateDeparture.Waiting(UpdateWaitingCode.Unknown);
            }
            if (result is { Outcome: UpdateDepartureOutcome.Committed, Transition: { } transition }) { departed = (request, transition); }
            if (result.Outcome == UpdateDepartureOutcome.Waiting && !record.Restore(request))
            {
                result = UpdateDeparture.Refused(ManageReason.Unavailable);
            }
        }
        finally { Volatile.Write(ref departing, 0); }
        log($"update now {request[..8]}: {result.Outcome.ToString().ToLowerInvariant()}{(result.Code is { } c ? $": {c}" : "")}");
        Changed();
        return result;
    }

    // host.update.depart (LocalApi lets only the app send it): DepartAsync, answered on the pipe.
    // A request that isn't a UUID is the app's mistake, an error rather than an outcome.
    public async Task<UpdateDepartResult> DepartForAppAsync(string request, bool keepRunning = false)
    {
        if (!UpdateProtocol.IsRequest(request)) { throw new ArgumentException($"{HostOps.UpdateDepart} needs the press's request (a UUID)"); }
        var d = await DepartAsync(request, keepRunning: keepRunning);
        return new UpdateDepartResult(d.Outcome switch
        {
            UpdateDepartureOutcome.Committed => UpdateDepartOutcome.Committed,
            UpdateDepartureOutcome.Waiting => UpdateDepartOutcome.Waiting,
            UpdateDepartureOutcome.Cleared => UpdateDepartOutcome.Cleared,
            _ => UpdateDepartOutcome.Refused,
        }, d.Code, d.Transition);
    }

    // Something Decorate reads changed outside the app's report: subscribers are sent the state again.
    void Changed()
    {
        lock (gate) { version++; }
        Push();
    }

    async Task<UpdateDeparture> LeaveAsync(UpdateNowParts parts, NowPress press, CancellationToken cancellationToken, bool keepRunning = false)
    {
        // Past its 15 minutes the press is not dropped (#6507): it no longer covers what the person
        // confirmed, so it leaves only a quiet machine.
        var ends = press.Signed.IssuedAt + UpdateProtocol.NowLife;
        var protection = await DeparturePolicyAsync(press, cancellationToken);
        if (PolicyCode(protection, press.Release, press.Batch, press.Unchecked) is { } blocked) { return UpdateDeparture.Refused(blocked); }
        UpdateState state;
        lock (gate) { state = StateLocked(); }
        if (state.Available != press.Release) { return UpdateDeparture.Refused(UpdateCode.ReleaseChanged); }
        if (Ineligible(parts) is { } early) { return UpdateDeparture.Refused(early); }
        QuietLease? lease = null;
        for (var i = 0; i < DepartTries && lease is null; i++)
        {
            var quiet = await parts.Lifecycle.TryAcquireQuiet(DepartWait, DeparturePurpose.Update, press.Signed, cancellationToken);
            lease = quiet.Value;
            // Only something being typed or delivered is waited out; anything else ends it now.
            if (lease is null && quiet.Reason is not (QuietBlockedReason.Typing or QuietBlockedReason.DeliveryInFlight or QuietBlockedReason.JournalUncertain))
            {
                return UpdateDeparture.Refused(ManageService.Reason(quiet.Reason));
            }
        }
        if (lease is not { } held) { return UpdateDeparture.Refused(ManageReason.NotQuiet); }
        var committed = false;
        try
        {
            if (time.GetUtcNow() >= ends && Busy(parts).CoveredBy(null) is var before and not UpdateBusyView.Cover.Covered)
            {
                return UpdateDeparture.Waiting(UpdateBusyView.WaitingCode(before));
            }
            // D3c, a slot install: the host stays, so nothing is announced, no restart slot spent and no departure committed;
            // the policy and the consent window are read again as at the commit, and the lease goes in finally.
            if (keepRunning)
            {
                protection = await RefreshPolicyAsync(cancellationToken);
                parts.Eligibility.Refresh();
                parts.OtherHosts.Refresh();
                // In CommitUpdateNow's order: its callback's consent window, cancellation and policy, then the commit's own
                // checks (eligibility among the purpose's conditions).
                if (time.GetUtcNow() >= ends && Busy(parts).CoveredBy(null) is var stillBusy and not UpdateBusyView.Cover.Covered) { return UpdateDeparture.Waiting(UpdateBusyView.WaitingCode(stillBusy)); }
                cancellationToken.ThrowIfCancellationRequested();
                if (PolicyCode(protection, press.Release, press.Batch, press.Unchecked) is { } changedPolicy) { return UpdateDeparture.Refused(changedPolicy); }
                // Last, as the commit does: the lease still held and the machine still quiet, refused with the commit's codes.
                // Another profile's host is no reason to refuse: that check keeps a departure from stopping a host another
                // profile uses, and a slot install stops none (C3; Eng, Dec 13). Everything else as the commit.
                if (parts.Lifecycle.CheckQuiet(held, skip: DepartureBlocker.OtherHostRunning) is { } notQuiet)
                {
                    return UpdateDeparture.Refused(notQuiet switch
                    {
                        DepartureBlocker.Ineligible => Ineligible(parts) ?? ManageReason.Changed,
                        var k => ManageService.Reason(k),
                    });
                }
                log($"update now: cleared for a slot install of {press.Release}, asked from {press.Signed.By}; the host keeps running");
                return UpdateDeparture.Cleared();
            }
            // #10759: the stop this departure leads to refuses while a headless session is not between turns, and a committed departure is
            // never given back (the watchdog restarts the host), so that is asked before anything is announced: the press waits, and the
            // host keeps serving with every session as it was.
            if (parts.HeadlessBlocker is { } headless && await headless(cancellationToken) is { } notBetween)
            {
                log($"update now: not departing yet: {notBetween}");
                return UpdateDeparture.Waiting(UpdateWaitingCode.TurnRunning);
            }
            var receipt = await parts.Lifecycle.AnnouncePlanned(held, cancellationToken);
            if (receipt.Value is null) { return UpdateDeparture.Refused(ManageService.Reason(receipt.Reason)); }
            // Outside the fence: read-only may probe processes, and other profiles' hosts are listed.
            // Before the last look at the press's life and eligibility.
            protection = await RefreshPolicyAsync(cancellationToken);
            parts.Eligibility.Refresh();
            parts.OtherHosts.Refresh();
            UpdateDeparture? late = null;
            var departure = parts.Manage.CommitUpdateNow(() =>
            {
                // Under the cap's lock: a busy machine past the consent window commits nothing.
                if (time.GetUtcNow() >= ends && Busy(parts).CoveredBy(null) is var after and not UpdateBusyView.Cover.Covered)
                {
                    late = UpdateDeparture.Waiting(UpdateBusyView.WaitingCode(after));
                    return null;
                }
                BeforeCommit?.Invoke();
                if (cancellationToken.IsCancellationRequested)
                {
                    late = UpdateDeparture.Refused(ManageReason.Cancelled);
                    return null;
                }
                if (PolicyCode(protection, press.Release, press.Batch, press.Unchecked) is { } changed)
                {
                    late = UpdateDeparture.Refused(changed);
                    return null;
                }
                return parts.Lifecycle.CommitDeparture(held);
            });
            if (late is not null) { return late; }
            if (departure is null) { return UpdateDeparture.Refused(ManageReason.Changed); }
            if (departure.Guard is not { } guard)
            {
                return UpdateDeparture.Refused(departure.Kind switch
                {
                    DepartureBlocker.Ineligible => Ineligible(parts) ?? ManageReason.Changed,
                    DepartureBlocker.OtherHostRunning => UpdateCode.OtherProfile,
                    var k => ManageService.Reason(k),
                });
            }
            committed = true;
            // Legacy sends no planned state, so nothing outside traces this restart to an update:
            // the host's own log does (SRE, settled decision 2).
            log($"restart for update: {state.Current ?? HostVersion} to {press.Release}, asked from {press.Signed.By}{(receipt.Value.Legacy ? "" : " (announced)")}" +
                $"{(NotChecked(protection) is { } notChecked ? $", bad-release protection {notChecked}: the person pressed through the warning" : "")}");
            _ = parts.Manage.NotifyUpdate(press.Signed, $"was updated now to {press.Release}");
            return UpdateDeparture.Committed(guard.Transition.ToString());
        }
        finally
        {
            // Not committed: the lease goes (a refused announcement or commit has let it go already).
            if (!committed) { held.Dispose(); }
        }
    }

    // The renewal is the host's, under its own lifetime (#6516): a caller that stops waiting (a
    // request or window gone) leaves it to finish and be kept for the next one.
    Task<HaltPolicySnapshot> RefreshPolicyAsync(CancellationToken cancellationToken = default) =>
        RenewPolicyAsync().WaitAsync(cancellationToken);

    async Task<HaltPolicySnapshot> RenewPolicyAsync()
    {
        await policyTurn.WaitAsync(Stopping);
        try
        {
            try { return policy = await ReadHaltPolicy(Stopping); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException
                or JsonException or InvalidOperationException or ReleaseDiscoveryException
                || e is OperationCanceledException && !Stopping.IsCancellationRequested)
            {
                log($"update policy: stored protection could not be read ({e.GetType().Name}); known halts retained");
                return policy = policy with { Fresh = false };
            }
        }
        finally { policyTurn.Release(); }
    }

    // An accepted press is not ended by a renewal that failed for now (a timeout, say) and is due
    // again within PolicyWait (#6516): the departure waits for it, up to three times, and goes on
    // only once the policy is fresh. A known halt, or a renewal not due in time, answers at once.
    async Task<HaltPolicySnapshot> DeparturePolicyAsync(NowPress press, CancellationToken cancellationToken)
    {
        var until = time.GetUtcNow() + PolicyWait;
        var protection = await RefreshPolicyAsync(cancellationToken);
        for (var i = 0; i < 3 && PolicyCode(protection, press.Release, press.Batch, press.Unchecked) == UpdateCode.PolicyUnreadable
            && protection is { Phase: HaltPolicyPhase.RetryPending or HaltPolicyPhase.Renewing, RetryAt: { } due } && due <= until; i++)
        {
            log($"update now: bad-release protection is being renewed; the departure waits for it until {due:O}");
            using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping);
            if (due > time.GetUtcNow()) { await Task.Delay(due - time.GetUtcNow(), time, both.Token); }
            protection = await RefreshPolicyAsync(cancellationToken);
        }
        return protection;
    }

    bool Fresh(HaltPolicySnapshot snapshot) =>
        snapshot.Fresh && snapshot.Policy is { Body.Length: > 0 } && snapshot.At is { } at
        && at <= time.GetUtcNow() && time.GetUtcNow() - at < ReleaseDiscovery.GithubRevalidateEvery;

    // host.log's audit of a press that went ahead unchecked (#3307): a verified policy not renewed
    // in time is stale; none, or none with a known time, is unreadable. Null while fresh.
    string? NotChecked(HaltPolicySnapshot snapshot) =>
        Fresh(snapshot) ? null : snapshot.Policy is { Body.Length: > 0 } && snapshot.At is not null ? "stale" : "unreadable";

    string? PolicyCode(HaltPolicySnapshot snapshot, string release, bool batch, bool uncheckedPolicy) =>
        snapshot.Policy?.Halted?.Contains(release, StringComparer.Ordinal) == true ? "halted"
        : !Fresh(snapshot) && (batch || !uncheckedPolicy) ? UpdateCode.PolicyUnreadable : null;

    // The Update purpose's eligibility read now, as the press's code: the switch, read-only (the
    // acting answer) and a sign-in; null while eligible.
    string? Ineligible(UpdateNowParts parts) =>
        !parts.Manage.RemoteManageOn ? ManageReason.Disabled
        : ReadOnly() is not null ? ManageReason.ReadOnly
        : parts.Manage.SignInPending ? UpdateCode.SignIn
        : null;

    // Under the gate: the exact instant the oldest counted press ages out, or null if allowed.
    DateTimeOffset? Limited(string peer, string kind)
    {
        var now = time.GetUtcNow();
        if (!pressed.TryGetValue((peer, kind), out var times))
        {
            // Room made first, so the entry let go is never this one: the one that pressed least
            // recently (or not at all within the window).
            while (pressed.Count >= DevicesKept) { pressed.Remove(pressed.MinBy(p => p.Value.Count > 0 ? p.Value.Last() : DateTimeOffset.MinValue).Key); }
            pressed[(peer, kind)] = times = new Queue<DateTimeOffset>();
        }
        while (times.Count > 0 && now - times.Peek() >= RateWindow) { times.Dequeue(); }
        if (times.Count < RateLimit) { return null; }
        return times.Peek() + RateWindow;
    }

    string AgainIn(DateTimeOffset retryAt)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling((retryAt - time.GetUtcNow()).TotalMinutes));
        return $"in {minutes} minute{(minutes == 1 ? "" : "s")}";
    }

    // Signed acceptance outlives dispatch expiry; only a terminal/replaced record drops its ask.
    // A disconnected or older app is not handed it, but does not erase it either.
    void Prune()
    {
        var now = time.GetUtcNow();
        asks.RemoveAll(a => a.Now is null ? now - a.At > AskKept
            : record?.Find(a.Request, now) is not { Outcome: "accepted", Done: false });
        foreach (var (request, at) in taken.Where(t => now - t.Value > AskKept).ToList()) { taken.Remove(request); }
    }

    // As usage.subscribe: the state now, then update.state whenever it changes, nothing ahead of
    // the response.
    object Subscribe(IProtocolChannel channel)
    {
        Subscriber s;
        long at;
        UpdateState state;
        lock (gate)
        {
            if (!subscribers.TryGetValue(channel, out s!))
            {
                subscribers[channel] = s = new Subscriber();
                _ = channel.Closed.ContinueWith(_ => { lock (gate) { subscribers.Remove(channel); } }, TaskScheduler.Default);
            }
            state = StateLocked();
            at = version;
            s.Sent = version;
            s.Open = false;
        }
        return new ChannelReply(Decorate(state, at), ch =>
        {
            lock (gate) { s.Open = true; }
            return PushAsync(ch, s);
        });
    }

    void Push()
    {
        List<(IProtocolChannel, Subscriber)> open;
        lock (gate) { open = [.. subscribers.Select(kv => (kv.Key, kv.Value))]; }
        foreach (var (ch, s) in open) { _ = PushAsync(ch, s); }
    }

    async Task PushAsync(IProtocolChannel channel, Subscriber s)
    {
        await s.Gate.WaitAsync();
        try
        {
            UpdateState state;
            long at;
            lock (gate)
            {
                if (!s.Open || version <= s.Sent) { return; }
                state = StateLocked();
                at = version;
            }
            // A machine that became read-only since the device subscribed serves it nothing more,
            // as it answers no update.get; what changed meanwhile is sent if it stops being.
            if (!channel.IsOpen || ReadOnly() is not null) { return; }
            await channel.SendEventAsync(UpdateProtocol.Event, Decorate(state, at));
            lock (gate) { s.Sent = at; }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { s.Gate.Release(); }
    }

    sealed class Subscriber
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long Sent;
        public bool Open;
    }
}
