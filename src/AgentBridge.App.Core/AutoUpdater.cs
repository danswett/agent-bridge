using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using static AgentBridge.App.Core.ObservedUpdater;

namespace AgentBridge.App.Core;

// Downloads updates in the background, and installs them as Settings' "When an update is ready"
// says, per machine and profile (owner decision on #689, 6674007815; Product, 6674016765):
// * Restart to update (for a machine a person uses, when a person chose it; #516): only when a person asks.
//   The release waits, ready (Ready), for as long as it takes: the app's banner and Settings offer
//   Restart to update. Before #516 the app installed by itself once the host had been idle for two
//   minutes, or after six hours whatever it was doing, and so exited under the person without a
//   word.
// * Install between turns (the default since Dec 14: machines take updates as often as they are offered): by itself, at the first moment no session
//   here has a turn running or a question waiting, over a snapshot settled for SettleFor (not
//   two minutes idle, which a machine of busy agents never reaches). A running turn does
//   not hold the update (#6500), nor does a pending question (#6530): with a complete snapshot,
//   it selects the install immediately. Once selected, new activity does not revoke the install (#6485).
//   It says "Needs you" instead. All of it at any time by default, or only inside the update window a person chose (#4468),
//   as the host's heal (HealHostAsync); a person's press is never held by the window.
// "Download updates automatically", on by default, per profile beside "Include pre-releases",
// checks on start and every half hour; a release it finds is downloaded at once. A download that fails is tried again in the background, more rarely each time
// (ObservedUpdater.HoldAfter), and never ends the app. A release that has waited longer than
// WaitAtMost, kept from the person by the machine (the host gone, another profile running from
// here, its status unreadable) or downloaded and simply not restarted into, is told to the owner
// as "Needs you" (#800), at most daily: a reminder, never an install. Set to Install between
// turns, only what keeps it from installing is told so: the machine refusing, a download failing,
//   or an unreadable session snapshot.
//
// Installing takes a person's press, unless When an update is ready is Install between turns
// (above), by the same path every way: the host stopped over the pipe,
// then Update.exe handed the checked copy of the package (PackageHandoff, #984), whose new version
// starts the host again; its first start
// shows a toast saying what changed (Announce).
// * Restart to update, at this machine (RestartToUpdateAsync): at once, whatever the sessions are
//   doing, since the app has warned the person first when a session here has a turn running or a
//   question waiting (WaitingOnYou): a question the host was carrying may then have to be answered
//   at the machine.
// * Install, pressed on another of the person's devices (Ask, below): at once, whatever the
//   sessions are doing (owner, Dec 9, #6362): sessions and questions are re-attached after the
//   update, so neither a turn running, a question waiting nor a wait for idle holds it (#6504, #6496).
//
// A read-only host (delivery.readOnly) and one beside a running agent-ha-bridge (G5) update too:
// those rules guard what other devices may do to this machine (the Home Assistant connector's
// Install button among them), and replacing this app and its host touches neither the sessions'
// consoles nor agent-ha-bridge. Never while another profile's app or host runs from this
// installation (Velopack stops every process in the package, busy or not, and restarts only this
// profile). A device's press also waits while the host cannot say what its sessions are doing (not
// running, or its sessions not yet read in full). Only this app's timer checks and downloads, and
// only a person's press installs, unless When an update is ready is Install between turns:
// nothing an agent can reach does.
//
// Asked (#51, docs/protocol/v1-update.md): another of the person's devices pressed Check or
// Install for this machine, and the host carried it here (UpdateReporter). A check is made at
// once. An install is checked first against the same refusals (another profile running from this
// installation, the host gone), then the latest release is found, downloaded and installed at
// once. Being asked stands in for "Download updates automatically"
// being on, for that release. How it ended (State.Last) is kept in the preferences, so an update
// that restarts the app is still reported, by the new version, with the press it answers.
//
// Update now (#1159, docs/protocol/v1-update.md, Going): an Install whose press the host verified
// as signed by the person, carrying what they confirmed it may go over. It is refused at once as an
// Install is, then found, downloaded and checked; it waits for a Codex usage check to end
// (usage-check, at most UsageCheckAtMost), but never for an idle wait; then the host is
// asked to leave (host.update.depart), which takes #805's quiet lease and compares what is busy with
// the confirmation. Sent back by it, the download is kept and the press waits for the next quiet
// moment (SettleFor), however long that takes: the host alone reads its 15 minutes (#6507). How it
// ended carries a code (UpdateResult.Code), and why it waits one too (UpdateState.WaitingCode).
// UpdateReporter tells the host this app carries it.
public sealed class AutoUpdater
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(50);
    // While the host the last update installed has failed (HostWatch), a fix is looked for this
    // often instead: roll forward only, nothing is downgraded (#568).
    public static readonly TimeSpan CheckAfterFailedHost = TimeSpan.FromMinutes(5);

    // Set after an update: watched when WatchHostAsync is called, by the app that update started.
    public HostWatch? Watch { get; init; }
    volatile bool hostFailed;

    // Watches the host for HostWatch.Window; if it failed, records the update as Failed with the
    // reason and moves to the faster checks. A host that connected, or one with no relay to reach, says nothing.
    public async Task WatchHostAsync(CancellationToken ct = default)
    {
        if (Watch is null) { return; }
        var result = await Watch.RunAsync(ct);
        if (result.End != HostWatchEnd.Failed) { return; }
        hostFailed = true;
        log($"update: the host failed after the update: {result.Reason}");
        var back = Returned;
        Remember(UpdateOutcome.Failed, result.Reason, back?.To, back?.Request, step: "host-start", from: back?.From);
    }
    // Set to Install between turns: how long no session here may have a turn running or a
    // question waiting, over a whole snapshot, before the update installs. Only for the snapshot
    // to settle (a reconnect's upserts arrive within seconds of its sessions.synced).
    public static readonly TimeSpan SettleFor = TimeSpan.FromSeconds(5);
    // After the machine stops refusing, leave this grace before a held update's "Needs you"
    // reminder. It never delays an install over a running turn (#6500).
    public static readonly TimeSpan ReturnGrace = TimeSpan.FromMinutes(20);
    // Set to Install between turns, an install that failed is not tried by itself again for a
    // while that doubles with each failure up to this (UpdateBackoff, kept in the preferences, as a
    // failed update restarts the app): every gap would otherwise stop the host for it again (the
    // host back from the failure is a gap). A person's Restart to update, or a device's Install,
    // still may at once.
    public static readonly TimeSpan InstallAgainAfter = TimeSpan.FromHours(1);
    // A press within this of the last check is answered from it, not by asking the feed again,
    // so a device pressing Check over and over costs the feed nothing.
    public static readonly TimeSpan CheckAgainAfter = TimeSpan.FromMinutes(1);
    // How long after a failed download it is not downloaded again, whoever asks.
    public static readonly TimeSpan DownloadAgainAfter = ObservedUpdater.DownloadAgainAfter;
    // How many presses are remembered as taken, across restarts.
    public const int TakenKept = 32;
    // How a press the app took and had not carried out when it last stopped (quit, signed out, the
    // machine restarted) ends: the next start says so, rather than leaving it to vanish.
    public const string Restarted = "the app on this machine restarted before carrying it out; press it again";
    // How a press the app came to only after the host had let it go ends (UpdateProtocol.Lapses).
    public const string Lapsed = "this machine's app did not take it within 10 minutes of the press; press it again";
    // The refusals that are the person's choice, which stop checks and downloads for as long as
    // they like. Every other refusal is the machine's (the host gone, another profile running, its
    // status unreadable), which must not stop them silently: on 2026-11-04 a VM's app lost its
    // link to a live host and sat on an old release for ~20 h, logging nothing (#800).
    public const string SwitchedOff = "Download updates automatically is off";
    public const string DevelopmentCopy = "this is a development copy";
    // The app's link to its host is not up: the host may not run, or the link may still be being made (a dev machine, Dec 14:
    // "not running" while its host served).
    public const string PressUnreported = "the host did not confirm it knew this press was under way, so nothing was installed; press it again";
    public const string HostGone = "the app is not connected to its host, so whether its sessions are busy cannot be told";
    // How long a link still being made is left to finish before it is ended and made again (#800's stuck link still is).
    public static readonly TimeSpan ConnectingGrace = TimeSpan.FromSeconds(30);
    // When this updater first saw the link's current attempt being made, and the link's leaving count then: any state but
    // Connecting since (connected, refused, not running) starts the next attempt's grace afresh.
    (long Left, DateTimeOffset At)? connectingSeen;
    long linkLeftConnecting;
    public const string SessionsUnread = "the host's sessions are not yet read in full, so whether they are busy cannot be told";
    // A refusal still in force is logged again this often, not only when it changes.
    public static readonly TimeSpan SayAgainAfter = TimeSpan.FromHours(1);
    // A release found or downloaded that has waited this long, kept from the person by the machine
    // or not restarted into, is told to the owner as "Needs you", in the state the devices see and
    // in the log (#800). Set to Restart to update nothing is forced then; set to Install between
    // turns it is only a reminder for a held update, never an install deadline (#6500).
    public static readonly TimeSpan WaitAtMost = TimeSpan.FromHours(6);
    // A host refusing every try's stop for a delivery or typing this long is "Needs you" without waiting out WaitAtMost:
    // a session's unsent text or a stuck delivery can hold it forever (#9035).
    public static readonly TimeSpan DeliveryHoldAtMost = TimeSpan.FromMinutes(30);
    // The owner is told again this often while it lasts; and an update made, or a press answered,
    // this recently is left for the devices to see, never replaced by a rate-limit hold's failure.
    public static readonly TimeSpan NeedsYouAgainAfter = TimeSpan.FromDays(1);
    // Re-attaching to a host the link has lost: at once, then backing off to this at most.
    public static readonly TimeSpan ReattachFirst = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan ReattachAtMost = TimeSpan.FromMinutes(30);
    // A host that does not answer, with no stop marker, is started by the app (#7795), at most
    // HostStartsAtMost times in HostStartsWindow, each given HostStartWait to answer.
    public const int HostStartsAtMost = 3;
    public static readonly TimeSpan HostStartsWindow = TimeSpan.FromDays(1);
    public static readonly TimeSpan HostStartWait = TimeSpan.FromMinutes(1);
    // Release checks the feed refused for its rate limit are held off for what it asks, or
    // otherwise for twice as long each time, up to this.
    public static readonly TimeSpan CheckBackoffAtMost = CheckEvery * 4;
    // A Retry-After or rate-limit reset further off than this is not believed.
    static readonly TimeSpan CheckHintAtMost = TimeSpan.FromDays(1);

    // Shared with Settings, whose checks and downloads it reports too.
    readonly ObservedUpdater updater;
    readonly HostConnection host;
    readonly HostManager manager;
    readonly Func<AppPreferences> prefs;
    readonly Action<AppPreferences> save;
    readonly Action<string> log;
    readonly Func<int?, string?> othersInPackage;
    readonly TimeProvider time;
    // The app's UI thread, where the sessions this reads change: the settle timer's tick is posted
    // there, never run on the timer's own thread (Copilot, r4488279939).
    readonly IUiDispatcher ui;
    // Names what holds files in the installation, or null: asked before the host is stopped
    // (HostManager.StopAndApplyAsync), so an update that cannot replace them stops nothing.
    readonly Func<CancellationToken, string?>? preflight;
    DateTimeOffset? checkedAt;
    DateTimeOffset? polledAt;
    bool relayChanged;
    // The last check's end, and its failure if it failed, which a press soon after is answered with.
    DateTimeOffset? lastCheckAt;
    string? lastCheckFailed;
    // The source (ObservedUpdater.Source) the last check asked, and the one this last looked at:
    // everything above that a check or a download set belongs to that source (SourceMoved).
    string? lastCheckSource;
    string seenSource;
    string? lastFailure;
    DateTimeOffset? idleSince;
    string? lastWhyNot;
    const int StatusReadAttempts = 3;
    int statusReadFailures;
    DateTimeOffset? statusReadRetryAt;
    DateTimeOffset? statusReadExhaustedAt;
    string? statusReadFailure;
    bool? observedWindowOpen;
    DateOnly? observedWindowDate;
    string? windowDecision;
    string? StatusRetryWaiting => statusReadRetryAt is not null
        ? $"{statusReadFailure}; {(Window.Held ? "updates are held on this machine"
            : !InUpdateWindow(time.GetUtcNow()) ? $"it waits for the update window {Window.Label}"
            : Window.AllDay ? "retrying" : "retrying inside the update window")}" : null;
    // When the refusal in force was last logged, and the owner last told of an update it holds.
    DateTimeOffset? saidAt;
    DateTimeOffset? neededYouAt;
    // When the machine last stopped refusing (ReturnGrace runs from it).
    DateTimeOffset? returnedAt;
    // Set to Install between turns: the tick due once a gap has settled (SettleFor), rather than
    // at the next minute's, which a short gap between turns would not last to.
    readonly object settleGate = new();
    ITimer? settle;
    // When the release found or downloaded first was (a newer one taking its place keeps it, so
    // releases every half hour cannot put "Needs you" off for good), and since when the person has
    // allowed updates without a break: the machine's own refusals never restart that (#800).
    DateTimeOffset? foundAt;
    DateTimeOffset? allowedSince;
    // When the machine was last asked whether anything else holds an update waited past
    // WaitAtMost (another profile running, the host's status unreadable).
    DateTimeOffset? probedAt;
    // The next re-attach to a lost host allowed, and the wait after it; what re-attaching last
    // logged, and when, so its lines come no more than hourly too.
    DateTimeOffset? reattachAt;
    TimeSpan reattachWait = ReattachFirst;
    readonly Queue<DateTimeOffset> hostStarts = new();
    // The host confirmed down (#7795): not answering, no stop marker, and the app's start of it failed or used up.
    bool hostDown;
    readonly Dictionary<string, DateTimeOffset> reattachSaid = new(StringComparer.Ordinal);
    // Release checks held off by discovery or the feed's rate limit, and why.
    DateTimeOffset? checksHeldUntil;
    string? checksHeld;
    bool discoveryHeld;
    // A refused press replaces LastUpdate, not the Current fact loaded at startup,
    // before this process has been able to complete a successful check.
    bool knownCurrent;
    // When the refused check came back: only a check that succeeded after that ends the hold.
    DateTimeOffset? heldAt;
    int rateLimited;
    string? lastProbe;
    string? deliveryHoldLoggedFor;
    // #9035: the run of installs each held by a delivery or typing, for its bound.
    string? deliveryHeldFor;
    DateTimeOffset deliveryHeldSince;
    int deliveryHeldCount;
    bool deliveryHeldLast, deliveryHeldStreak;
    // Held by a tick, and by Restart to update from before it reads the release downloaded until
    // it has installed it or given up: neither changes what the other is working with.
    readonly SemaphoreSlim work = new(1, 1);
    int again;
    // Presses from other devices being carried out, and whether the install one has been checked
    // against the refusals yet.
    readonly object asks = new();
    string? checkRequest;
    string? installRequest;
    // Copilot on #8730: when each live request and the last result came, so a failure or refusal newer than the request still
    // published (a local Restart's, or a device's Install under one) shows as itself, not "ready"; a check under a held Install doesn't. Under asks.
    long order, checkOrder, installOrder, localOrder, lastOrder;
    string? lastOrderRequest;
    bool lastOrderLocal;
    // An accepted press's original identity, revalidated on each retry, by the next start too (Resume).
    UpdateAcceptedOn? accepted;
    UpdateAcceptedOn? Identity(string request, HostStatus? s) => s is null ? null : new(request, s.Account?.AccountId, s.Relay.Url, s.Profile, s.Folder, s.Machine.Id, manager.Layout.ProfileFolder);
    string? acceptedHostFailure;
    string? installVetted;
    string? installTpmDeferred;
    bool installNeedsRevet;
    string? installStatusRecovered;
    // The main link's connection whose status read failed (HostConnection.ConnectionNumber), until
    // the main link answers one again.
    long installStatusLostLink = -1;
    volatile bool checkNow;
    // From stopping the host for an install until it fails (success ends the app).
    volatile bool installing;
    DateTimeOffset? installingAt;
    // Update now (#1159, docs/protocol/v1-update.md): the install press is one, with its terms (the
    // release shown, what was confirmed, the end of its life) and who pressed it; null for a plain
    // Install. Why it waits (UpdateWaitingCode); since when its usage-check hold has run, kept when a
    // new press replaces it there so the 11 minutes don't start again; and whether the host sent it
    // back to wait for the next quiet moment.
    UpdateNowAsk? installNow;
    string? installBy;
    string? nowWaiting;
    DateTimeOffset? usageHoldSince;
    bool nowWaitsForQuiet;
    // The host's waiting code while an Update now waits for a quiet moment, which a usage-check
    // hold under it gives way to and returns to.
    string? quietCode;
    // An Update now the host departed for, its install interrupted from within before hand-over:
    // kept, and departed for again once quiet (the same live host answers committed again, a
    // restarted one changed); and when an interrupted check, download or install is tried again.
    string? interruptedDeparture;
    DateTimeOffset? interruptedRetryAt;

    // How long an Update now waits for a Codex usage check on the host to end (#238, settled Q5):
    // HostManager.ProbeWait, the wait every install gives one.
    public TimeSpan UsageCheckAtMost { get; init; } = TimeSpan.FromMinutes(11);
    // How long the host may take to answer host.update.depart: its lease is tried for about a
    // minute (6 x 10 s), then it announces and commits.
    public static readonly TimeSpan DepartWait = TimeSpan.FromMinutes(3);

    bool NowPress => installNow is not null && installRequest is not null;

    public Func<TimeSpan, Task>? ClientsEnded { get; init; }
    // Sends the host this state and waits for its ACK (UpdateReporter), so the stop never overtakes it (GPT on #8730).
    public Func<Task<bool>>? Reporting { get; set; }
    internal static readonly TimeSpan ClientsWait = TimeSpan.FromSeconds(10);

    // othersInPackage(this host's pid): another profile's app or host running from this
    // installation, which an update would stop; null when there is none. updater: the app's
    // ObservedUpdater, which Settings uses too, so what Settings does is reported as well.
    // A release downloaded is said by the app's banner and Settings, never a toast: toasts are
    // for what waits on the person, and an update can wait (Creative, #231 for a found agent).
    public AutoUpdater(IUpdater updater, HostConnection host, HostManager manager, Func<AppPreferences> prefs, Action<AppPreferences> save, Action<string> log,
        Func<int?, string?> othersInPackage,         TimeProvider? time = null, IUiDispatcher? ui = null,
                Func<CancellationToken, string?>? preflight = null)
    {
                this.preflight = preflight;
        this.updater = updater as ObservedUpdater ?? new ObservedUpdater(updater, time);
        this.updater.Changed += Changed;
        seenSource = this.updater.Source;
        this.host = host;
        this.manager = manager;
        this.prefs = prefs;
        knownCurrent = prefs().LastUpdate?.Outcome == UpdateOutcome.Current;
        this.save = SaveTaken = save;
        this.log = log;
        this.othersInPackage = othersInPackage;
        this.time = time ?? TimeProvider.System;
        this.ui = ui ?? InlineDispatcher.Instance;
        this.updater.PersistDownloads(prefs().UpdateDownloadTarget, target => save(prefs() with { UpdateDownloadTarget = target }), log);
        // A turn starting or a question arriving between ticks starts the idle wait again; so does a
        // snapshot read in full again (a reconnect, a gap), so idle seen before it does not count.
        // Nothing installs while one is being read (Due), and every reconnect ends in one.
        // A session read past a field breaks the idle run too, even when one read in full follows
        // it before the next tick: the idle time before it is no evidence about the time after.
        host.Sessions.Upserted += s => { if (Busy(s) || host.Sessions.Unsure) { (idleSince, healIdleSince) = (null, null); } else { Gap(); } };
        host.Sessions.Synced += () => { (idleSince, healIdleSince) = (null, null); Gap(); };
        host.Changed += () =>
        {
            lock (asks) { if (!DeferInstallForTpm()) { installTpmDeferred = null; } }
            if (host.State != LinkState.Connecting) { Interlocked.Increment(ref linkLeftConnecting); }
            if (TurnWait != shownTurnWait) { shownTurnWait = TurnWait; TurnWaitChanged?.Invoke(); }
        };
        Resume();
        // A release an earlier run downloaded and the person has not restarted into yet: ready now,
        // before any check (offline, or the feed refusing for a while, #530), as it was when that
        // run ended. Velopack no longer applies it by itself on this start (Program).
        if (this.updater.InstalledVersion is not null && this.updater.Ready is { } downloaded) { Downloaded(downloaded); }
    }

    // The presses the app before this start had taken and not finished (UpdateInstallPress,
    // UpdateCheckAsked). One an update answered was reported by Announce, with its request. An
    // accepted install press (D2) is carried out now, through the same ticks, however old (#6507:
    // the host's departure checks decide), unless its update was handed over or applied. Anything
    // else, an older app's press saved by its request alone or a record missing what the replay is
    // checked by (Complete) included, is ended as Restarted (the install first, there being one last outcome).
    void Resume()
    {
        var p = prefs();
        var journal = p.UpdateInProgress;
        var press = p.UpdateInstallPress;
        var install = press?.Request ?? p.LegacyInstallAsked;
        if (journal is null && press is null && install is null && p.UpdateCheckAsked is null) { return; }
        var broken = press is not null && !Complete(press);
        var resumes = press is not null && !broken && press.Request != p.LastUpdate?.Request && !p.UpdateHandedOver && p.UpdatedFrom is null;
        var left = new[] { resumes ? null : install, p.UpdateCheckAsked }.FirstOrDefault(r => r is not null && r != p.LastUpdate?.Request);
        var refused = left is not null || broken;
        var interrupted = refused || (journal is not null && !(resumes && journal.Request == press!.Request));
        // Consume the journal and record the interruption together: another process loss must not
        // erase it, nor may saved progress revive an install or claim it succeeded.
        save(p with
        {
            UpdateInstallPress = resumes ? press : null,
            LegacyInstallAsked = null,
            UpdateCheckAsked = null,
            UpdateInProgress = null,
            LastUpdate = !interrupted ? p.LastUpdate : new UpdateResult
            {
                Outcome = refused ? UpdateOutcome.Refused : UpdateOutcome.Failed,
                Reason = refused ? Restarted : "the app on this machine restarted before the update work finished",
                From = journal?.From ?? updater.InstalledVersion,
                To = journal?.To,
                Request = left ?? journal?.Request,
                Step = journal?.Phase.ToString().ToLowerInvariant(),
                At = time.GetUtcNow(),
            },
        });
        if (interrupted) { log("update: interrupted work from before the app restarted was not carried out"); }
        if (!resumes) { return; }
        lock (asks) { (installRequest, installNow, installBy, accepted) = (press!.Request, press.Now, press.Now is null ? null : press.By, press.On); }
        checkNow = true;
        log($"update: {(press.Now is not null ? "update now" : "install")} accepted before the app restarted is carried out");
    }

    // Everything a replay is checked by: the request, when it was pressed, the host it was accepted
    // on (revalidated, VetAsync), and for an Update now its release and signed life and its device.
    static bool Complete(UpdatePress p) => UpdateProtocol.IsRequest(p.Request) && p.At is not null
        && p.On is { } on && on.Request == p.Request && new[] { on.Profile, on.Folder, on.Machine, on.AppProfile }.All(f => !string.IsNullOrEmpty(f))
        && (p.Now is null || p.Now is { Release.Length: > 0 } now && now.Until != default && !string.IsNullOrEmpty(p.By));

    // The presses being carried out, kept in the preferences for Resume.
    void Keep()
    {
        string? install, check;
        lock (asks) { (install, check) = (installRequest, checkRequest); }
        var p = prefs();
        var press = install is null ? null : p.UpdateInstallPress?.Request == install ? p.UpdateInstallPress : new UpdatePress(install);
        if (p.UpdateInstallPress != press || p.UpdateCheckAsked != check) { save(p with { UpdateInstallPress = press, UpdateCheckAsked = check }); }
    }

    // A press taken on is saved, with the presses, before ownership is reported. The app's SaveTaken
    // throws when the disk refuses it, and the press is not taken (UpdateReporter retries).
    public Action<AppPreferences> SaveTaken { private get; init; }
    // press: the install press taken, its one record (UpdateInstallPress); null keeps the one there.
    void Take(string request, string? check, UpdatePress? press = null) => SaveTaken(prefs() with
        { UpdateInstallPress = press ?? prefs().UpdateInstallPress, UpdateCheckAsked = check, UpdateTaken = [.. (prefs().UpdateTaken ?? []).Append(request).TakeLast(TakenKept)] });

    // The release found and downloaded, waiting for a person to install it.
    public string? Pending { get; private set; }

    // Whether the app's window is open now (#1167): an install begun while it is shows the Updating
    // screen there, and the next start opens it again. Never one that is closed: an update a device
    // started on an unattended machine pops no window (#1159). Read off the UI thread.
    public Func<bool> WindowOpen { get; init; } = () => false;

    // The app's diagnostics journal (#737 S5): each update step by its code, outcome and duration, never a message.
    public IDiagnosticsJournal? Journal { get; init; }

    // Written in order off the caller's thread, so a slow journal never holds an update or the UI up; only the handoff
    // waits, for JournalFlushAtMost, so its record is not lost with the process.
    public static readonly TimeSpan JournalFlushAtMost = TimeSpan.FromSeconds(2);
    readonly object journalGate = new();
    Task journalWrites = Task.CompletedTask;
    internal Task JournalWrites { get { lock (journalGate) { return journalWrites; } } }

    void Journalled(UpdateStepCode step, long started, string? version, JournalOutcome? outcome = null, Exception? failure = null)
    {
        if (Journal is not { } journal) { return; }
        try
        {
            // An HttpClient timeout is a failure; only the app's own cancellation is Cancelled (InternalCancellation).
            var entry = JournalEvents.UpdateStep(step, outcome ?? (failure is null ? JournalOutcome.Ok
                : InternalCancellation(failure) ? JournalOutcome.Cancelled : JournalOutcome.Failed), time.GetElapsedTime(started), version, failure);
            lock (journalGate)
            {
                journalWrites = journalWrites.ContinueWith(_ =>
                {
                    try { journal.Record(entry); }
                    catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { }
    }

    // The release being installed, while the window that was open when the install began shows the
    // Updating screen (#1167); null otherwise. Nothing waits for it: the screen stays as long as
    // the host's stop and the hand-over to Update.exe take, and goes if the install fails.
    public string? Updating => installing ? updatingIn : null;
    string? updatingIn;
    string? fileWait;

    // While the install's host stop waits for headless sessions to finish their turn (#10449), as the host reports it: what the
    // Updating screen says instead of looking hung. Null otherwise, and from an older host. Not StateChanged: UpdateReporter
    // reports on each of those.
    public UpdateTurnWait? TurnWait => installing && host.State == LinkState.Connected ? host.Status?.UpdateTurnWait : null;
    public event Action? TurnWaitChanged;
    UpdateTurnWait? shownTurnWait;

    // The release downloaded and waiting for the person (the banner's and Settings'
    // Restart to update), or null while there is none, it is being installed, or the updater no
    // longer has it ready (a later check found a newer one, still downloading or held after a
    // failure): never offered when pressing it could not install it.
    public string? Ready => installing || updater.InstalledVersion is null || seenSource != updater.Source || updater.Ready != Pending ? null : Pending;

    // The release this app runs and the one its host reports, for the skew the banner says (#2869 G2,
    // SkewNote): the banner only says it. Null for what is not known: not installed by the updater,
    // or a host not connected now.
    public (string? App, string? Host) Versions => (updater.InstalledVersion, host.State == LinkState.Connected ? host.Status?.Version : null);

    // What a restart now would interrupt on this machine, for the warning Restart to update gives
    // first; null when nothing here is waiting on the person.
    public string? WaitingOnYou => RestartWarning.For(host);

    // State changed: what UpdateReporter sends the host for the account's other devices.
    public event Action? StateChanged;

    public const string NotInstalled = "this copy of the app was not installed by its updater, so it cannot update";

    UpdateBack? Returned => prefs().UpdateReturned is { From.Length: > 0, To.Length: > 0 } back
        && back.To == updater.InstalledVersion ? back : null;

    // What this machine's updater is doing, for the account's other devices.
    public UpdateState State
    {
        get
        {
            var installed = updater.InstalledVersion;
            string? request;
            bool requestNow;
            string? nowCode;
            string? newer;
            lock (asks)
            {
                request = installRequest ?? checkRequest;
                requestNow = installRequest is not null && installNow is not null;
                nowCode = requestNow ? nowWaiting : null;
                var fallback = installRequest is null && checkRequest is null;
                var live = installRequest is not null ? installOrder : checkRequest is not null ? checkOrder : localOrder;
                // A local press under way is newer than any earlier refusal, even beside a retained device request.
                if (localAttempt is not null) { live = Math.Max(live, localOrder); }
                request ??= localAttempt;
                newer = request is not null && lastOrderRequest != request && lastOrder > live && (fallback || lastOrderLocal) ? lastOrderRequest : null;
            }
            var lastUpdate = prefs().LastUpdate;
            var now = fileWait is not null ? UpdatePhase.Waiting : installing ? UpdatePhase.Installing : updater.Phase;
            var shown = now is not (UpdatePhase.Checking or UpdatePhase.Downloading or UpdatePhase.Installing) && newer is not null && lastUpdate is { Outcome: UpdateOutcome.Failed or UpdateOutcome.Refused } last && last.Request == newer ? newer : request;
            // A refusal shows over a resting request only (GPT on #8730), and isn't an Update now: devices would read it as superseding theirs.
            if (shown != request) { (requestNow, nowCode) = (false, null); }
            // A release downloaded that will install because a device asked, at once,
            // or because this machine installs between turns. One downloaded and waiting for
            // Restart to update is plain Idle with it Available: a device's Install is then what
            // installs it.
            var waiting = now == UpdatePhase.Idle && Pending is not null && installed is not null && (installRequest is not null || (BetweenTurns && prefs().AutoUpdate));
            // What the last check found, from here or from Settings: still there when its download
            // failed, and gone when a later one found nothing newer.
            // A release an earlier run downloaded is available too, before any check, and while
            // the feed refuses (#530): the banner here offers it, so devices may press Install.
            var available = updater.Found ?? updater.Ready;
            return UpdateProtocol.Fit(new UpdateState
            {
                Current = installed,
                Installer = installed is not null,
                Unavailable = installed is null ? NotInstalled : null,
                Available = available,
                Notes = available is not null ? updater.PendingNotes : null,
                Skipped = available is null ? updater.SkippedPrerelease : null,
                CheckedAt = updater.FoundAsOf,
                CheckSource = updater.CheckSource,
                GitHubRemaining = updater.GitHubRemaining,
                GitHubQuotaAt = updater.GitHubQuotaAt,
                Phase = waiting ? UpdatePhase.Waiting : now,
                Progress = now == UpdatePhase.Downloading ? updater.Progress : null,
                Bytes = now == UpdatePhase.Downloading ? updater.Bytes : null,
                Total = now == UpdatePhase.Downloading ? updater.Total : null,
                Downloaded = updater.Downloaded,
                Installing = installing ? installingAt : null,
                Back = Returned,
                // "Needs you" once the update has waited past WaitAtMost (#800), here too while the
                // phase stays Idle: Waiting would hide the devices' Install, and say it installs.
                Waiting = fileWait ?? (waiting ? (nowCode is not null ? NowWaits(nowCode) : WaitingFor()) : NeedsYou(time.GetUtcNow())),
                Request = shown,
                // An Update now (#1159): the press in request is one, and, while it waits, why, as
                // a code the devices word themselves (Waiting stays for the log and older clients).
                RequestNow = requestNow,
                WaitingCode = waiting ? nowCode : null,
                // Installs without being asked only when set to Install between turns (#689): the
                // devices see which this machine does without a field of its own. The switch only
                // downloads (#516).
                Automatic = BetweenTurns && prefs().AutoUpdate,
                Last = lastUpdate,
            });
        }
    }

    // An Update now waiting, for the log and older clients (newer ones word WaitingCode themselves).
    string NowWaits(string code) => code switch
    {
        UpdateWaitingCode.UsageCheck => $"{lastProbe ?? "a Codex usage check is running"}; Update now goes once that is done",
        UpdateWaitingCode.TurnRunning => "Update now waits for the current turn to finish",
        UpdateWaitingCode.QuestionWaiting => "Update now waits for a question to be answered",
        _ => "Update now waits until the host can tell the sessions are quiet",
    };

    string WaitingFor()
    {
        var now = time.GetUtcNow();
        // Due, but held for a usage probe on the host (#238): without it, devices read the gap or
        // an install deadline while every look waited on the probe.
        return (discoveryHeld ? checksHeld : null) ?? StatusRetryWaiting ?? NeedsYou(now) ?? lastWhyNot
            ?? (Pending is { } to && DeliveryRetryAt(to, now) is { } retry ? HeldWaiting($"{DeliveryHold}{deliveryHoldDetail}; retrying at {retry.ToLocalTime():t}") : null)
            ?? (lastProbe is { } probe ? $"{probe}; it installs once that is done" : null) ?? Busyness();
    }

    string HeldWaiting(string rest) =>
        InTurnNames(Bytes("Update waiting: ; ") + Bytes(rest)) is { } names ? $"Update waiting: {names}; {rest}" : rest;

    // Older hosts can still report this line; newer automatic installs carry the question through.
    public const string QuestionLine = "Update ready \u00b7 waiting for a question to be answered";
    // Unasked, an install holds while bad-release protection here is stale or unreadable (#3307).
    public const string PolicyHold = "bad-release protection could not be checked on this machine; it installs once it can be";

    string Busyness()
    {
        // A device's Install waits on nothing its sessions do (#6504, #6496): only its download and check.
        if (installRequest is not null || !BetweenTurns) { return "another device asked for it; it installs as soon as it is ready here"; }
        // Install between turns: the update window, the gap settling, or a session hold.
        var now = time.GetUtcNow();
        if (!InUpdateWindow(now)) { return Window.Held ? "updates are held on this machine; it waits for your press" : $"it waits for the update window {Window.Label}"; }
        if (FailedRetryAt(now) is not null) { return "update failed; trying again soon, or at Restart to update"; }
        if (PolicyUnchecked) { return PolicyHold; }
        return Idle ? "it installs between turns, as soon as this machine's sessions are read and still idle"
            : AutomaticSessionHold() ?? "it installs between turns without waiting for a running turn or question";
    }

    // Set to Install between turns (Settings' "When an update is ready").
    bool BetweenTurns => prefs().WhenReady == UpdateWhenReady.InstallBetweenTurns;

    // The update window (#4468): what installs unasked, Install between turns and the host's heal, goes at any time by
    // default (owner, Dec 13 10:27 PT), or only inside the window a person chose; outside it a ready release waits and the
    // state says so. A person's press (Restart to update, a device's Install, Update now) never waits for it.
    InstallWindow Window => InstallWindow.Of(prefs());
    bool InUpdateWindow(DateTimeOffset now) => Window.IsOpen(now);

    // When to remind the person of a held automatic update, never when to install over a turn.
    DateTimeOffset ReminderAt(DateTimeOffset now)
    {
        var at = WaitFrom(now) + WaitAtMost;
        return returnedAt is { } back && back + ReturnGrace > at ? back + ReturnGrace : at;
    }

    // An unread snapshot still holds admission. Pending questions rehydrate from the agents'
    // unchanged transcripts after the host returns; installing neither answers nor ends them.
    string? AutomaticSessionHold() =>
        !HostDown && (host.State != LinkState.Connected || !host.Sessions.Complete || host.Sessions.Unsure) ? CannotTellQuestions : null;

    public const string CannotTellQuestions = "whether a question is waiting on this machine cannot be told, and installing stops its host";

    // The person's own choice: anything else that refuses is the machine holding the update.
    static bool Chosen(string why) => why is SwitchedOff or DevelopmentCopy;

    // The release waiting: the one offered for Restart to update, or else the newest found, not
    // yet downloaded (its download failing), or else the one this last had.
    string? Held => Ready ?? updater.Found ?? Pending;

    // Where WaitAtMost runs from: the release first found, and no earlier than the person last
    // allowed updates (the switch turned on, or a device's press with it off).
    DateTimeOffset WaitFrom(DateTimeOffset now)
    {
        var from = foundAt ?? now;
        var allowed = allowedSince ?? now;
        return allowed > from ? allowed : from;
    }

    // Why an update has waited longer than WaitAtMost, or null while it has not, or the person
    // chose that (the switch off; a development copy never updates). The machine holding it (the
    // host gone, another profile running, its status unreadable, its sessions unread), or, with
    // nothing holding it, a release downloaded and waiting for the person: a person who never
    // restarts goes as stale as a machine that is stuck, so both are told (#800, SRE on #719).
    string? NeedsYouWhy(DateTimeOffset now)
    {
        if (statusReadRetryAt is not null) { return null; }
        // #9035: every try's stop refused for a delivery or typing, past its own bound.
        if (updater.InstalledVersion is not null && Held is not null && foundAt is not null && deliveryHeldLast
            && deliveryHeldFor == Held && now - deliveryHeldSince >= DeliveryHoldAtMost)
        {
            var held = $"{DeliveryHold}{deliveryHoldDetail} on all {deliveryHeldCount} tries since {deliveryHeldSince.ToLocalTime():t}";
            // #9044: the way past it, a person's press (#9043), is said in full; the names shorten around it, never it.
            return InTurnNames(Bytes(NeedsYouPrefix(now)) + Bytes(held) + Bytes("; ") + Bytes("; " + PausesAndInstalls)) is { } names
                ? $"{held}; {names}; {PausesAndInstalls}" : held;
        }
        if (updater.InstalledVersion is null || Held is null || foundAt is null || now - WaitFrom(now) < WaitAtMost) { return null; }
        if (lastWhyNot is { } why) { return Chosen(why) ? null : why; }
        if (Ready is not null)
        {
            // A device's Install held past it by a usage probe on the host (#238) says so, not the
            // sessions it no longer waits for.
            if (Asked(UpdateAskKind.Install) is not null) { return lastProbe ?? Busyness(); }
            // An unread snapshot holds an automatic install, never a running turn or question.
            if (BetweenTurns) { return now >= ReminderAt(now) && InUpdateWindow(now) ? AutomaticSessionHold() : null; }
            return WaitsForRestart;
        }
        // Not offered: a newer release found since, whose download keeps failing, is the reason,
        // never "waits for Restart" for one the banner no longer offers.
        return updater.Found is { } newest && updater.Ready != newest && updater.RetryAt is not null ? DownloadFailing : null;
    }

    public const string WaitsForRestart = "it is downloaded and waits for Restart to update on this machine";
    // A press suspends only keepers that run from this installation; one in a turn elsewhere keeps running and registers
    // again with the new host (inbox-contract §7.6), so "pauses them" would over-promise.
    public const string PausesAndInstalls = "Restart to update on this machine installs, pausing those that run from this installation; the others keep running";
    public const string DownloadFailing = "its download keeps failing, and is tried again in the background";

    // "Needs you: the update to X has waited since T because Y", or null (NeedsYouWhy). A reminder
    // only: nothing installs because of it.
    string? NeedsYou(DateTimeOffset now) =>
        NeedsYouWhy(now) is { } why ? $"{NeedsYouPrefix(now)}{why}" : null;

    string NeedsYouPrefix(DateTimeOffset now) => $"Needs you: the update to {Held} has waited since {WaitFrom(now).ToLocalTime():g} because ";

    // A press from another device (UpdateReporter): Check, or Install now. A newer press of the
    // same kind takes over from an older one, whose device then sees another request under way.
    // The tick it starts, which is already done if one was running (that one runs again for it).
    // at: ordinary asks lapse after UpdateProtocol.Lapses. A signed Update now was already
    // accepted durably; its age is checked by the host at departure, not by dispatch.
    // now: an Update now (#1159), with its terms; by: the device that pressed it, for the log.
    public Task Ask(UpdateAskKind kind, string request, DateTimeOffset? at = null, UpdateNowAsk? now = null, string? by = null)
    {
        // Only an Install is ever an Update now.
        if (kind != UpdateAskKind.Install) { now = null; }
        // Taken before, by this app or the one before a restart: carried out once.
        var taken = prefs().UpdateTaken ?? [];
        if (taken.Contains(request)) { return Task.CompletedTask; }
        if (now is null && at is { } pressed && time.GetUtcNow() - pressed > UpdateProtocol.Lapses)
        {
            Take(request, checkRequest);
            log("update: a press that had lapsed was not carried out");
            Remember(UpdateOutcome.Refused, Lapsed, null, request, now is null ? null : ManageReason.Expired);
            return Task.CompletedTask;
        }
        lock (asks)
        {
            if (kind == UpdateAskKind.Install)
            {
                // An Update now replacing one held for a usage check keeps the hold's start (set only
                // while a hold runs), so its 11 minutes don't start again (Going, step 2), however
                // many presses replace it; anything else starts afresh, and a press replacing one
                // that waits for a quiet moment is tried at once (its own confirmation is fresh).
                var hold = now is not null && installNow is not null ? usageHoldSince : null;
                // Only a press taken on a connected link is bound: one taken while it reconnects
                // (a TPM retry, #6586) is refused as before.
                var incoming = host.State == LinkState.Connected ? Identity(request, host.Status) : null;
                Take(request, checkRequest, new UpdatePress(request, at ?? time.GetUtcNow(), now, now is null ? null : by, incoming));
                installRequest = request;
                installOrder = ++order;
                accepted = incoming;
                acceptedHostFailure = null;
                installVetted = null;
                interruptedDeparture = null;
                (installTpmDeferred, installStatusRecovered, installNeedsRevet) = (null, null, false);
                (installNow, installBy, usageHoldSince, nowWaitsForQuiet, quietCode) = (now, now is null ? null : by, hold, false, null);
                nowWaiting = hold is not null ? UpdateWaitingCode.UsageCheck : null;
            }
            else { Take(request, request); checkRequest = request; checkOrder = ++order; }
        }
        Keep();
        log($"update: {(now is not null ? "update now" : kind == UpdateAskKind.Install ? "install" : "check")} asked for");
        interruptedRetryAt = null;
        checkNow = true;
        Changed();
        return TickAsync();
    }

    internal bool HasTaken(string request) => prefs().UpdateTaken?.Contains(request) == true;

    // How an Update now ends that an older host refused past its life (15 minutes from its
    // signature), its download kept and offered as before; and one a Codex usage check held past
    // UsageCheckAtMost. A press is no longer dropped here for its age (#6507).
    public const string Expired = "this Update now was not carried out within 15 minutes of the press; press it again";
    public const string UsageCheckHeld = "a Codex usage check on this machine was still running after 11 minutes, and installing would cut it off; press it again";

    void Changed()
    {
        var state = State;
        // The journal a restart resumes from keeps the live request, not a refusal shown over it.
        string? live;
        lock (asks) { live = installRequest ?? checkRequest ?? localAttempt; }
        // A ready release waiting between turns is restored from Ready, not interrupted work.
        var journal = state.Phase == UpdatePhase.Idle || (state.Phase == UpdatePhase.Waiting && live is null && fileWait is null) ? null
            : new UpdateJournal(state.Phase, state.Current, state.Available, live);
        var p = prefs();
        if (p.UpdateInProgress != journal) { save(p with { UpdateInProgress = journal }); }
        StateChanged?.Invoke();
    }

    // Ends a press, the one that was being carried out (a newer one that came meanwhile is left
    // for the next tick): how it went, kept for the devices, and across the restart an update makes.
    // code: for an Update now, why, as a code the devices word themselves (UpdateResult.Code); a
    // plain Install or Check carries none.
    void Finish(ref string? field, string? request, UpdateOutcome outcome, string? reason, string? to = null, string? code = null, string? step = null)
    {
        if (request is null) { return; }
        if (outcome == UpdateOutcome.Refused && reason == HostGone && RetainsAccepted(request))
        {
            if (reason != acceptedHostFailure) { log("update: accepted press retained for host recovery: host unavailable"); }
            acceptedHostFailure = reason;
            return;
        }
        var now = false;
        lock (asks)
        {
            if (field != request) { return; }
            if (request == installRequest)
            {
                now = installNow is not null;
                accepted = null;
                interruptedDeparture = null;
                (installTpmDeferred, installStatusRecovered, installNeedsRevet) = (null, null, false);
                (installNow, installBy, nowWaiting, usageHoldSince, nowWaitsForQuiet, quietCode) = (null, null, null, null, false, null);
            }
            field = null;
        }
        Keep();
        log($"update: asked {outcome.ToString().ToLowerInvariant()}{(reason is null ? "" : $": {reason}")}{(now && code is not null ? $" ({code})" : "")}"
            + (outcome == UpdateOutcome.Refused ? $" (reason={code ?? RefusalCode(reason ?? "")})" : ""));
        Remember(outcome, reason, to, request, now || code == SlotDiskBudget.LowDisk ? code : null, step);
    }

    void Remember(UpdateOutcome outcome, string? reason, string? to, string? request, string? code = null, string? step = null, string? from = null)
    {
        lock (asks) { (lastOrder, lastOrderRequest, lastOrderLocal) = (++order, request, request is not null && request == localAttempt); }
        save(prefs() with
        {
            UpdateInProgress = null,
            LastUpdate = new UpdateResult { Outcome = outcome, From = from ?? updater.InstalledVersion, To = to, Reason = reason, Request = request, Code = code, Step = step, At = time.GetUtcNow() },
        });
        Changed();
    }

    // A waiting Update now no longer held by a usage check (the check over, or the machine busy
    // again before it was asked): why it waits is the host's again, and the next hold starts afresh.
    void HoldOver()
    {
        lock (asks)
        {
            if (installNow is null) { return; }
            usageHoldSince = null;
            if (nowWaiting == UpdateWaitingCode.UsageCheck) { nowWaiting = quietCode; }
        }
    }

    // Why nothing may be checked for or installed here, as the host last said, or null when it may.
    // Asked: a person pressed Install on another device, which stands in for the switch.
    public string? WhyNot(bool asked = false)
    {
        if (!asked && !prefs().AutoUpdate) { return SwitchedOff; }
        if (updater.InstalledVersion is null) { return DevelopmentCopy; }
        if ((host.State != LinkState.Connected || host.Status is null) && !(HostDown && !asked && !manager.StopMarked)) { return HostGone; }
        return null;
    }

    // Down, as the app last found it, and not connected since: no host runs a turn or holds a
    // question here, so an automatic install need not read its sessions, and a release that fixes
    // it is not held behind it (#7795). A press came through a host, and departs through one: it
    // still waits for it.
    bool HostDown => hostDown && host.State != LinkState.Connected;

    bool SessionsKnown => HostDown || host.Sessions.Complete && !host.Sessions.Unsure;

    static bool Busy(Session s) => s.Question is not null || s.Status is SessionStatus.Working or SessionStatus.Waiting;

    // No turn running and no question waiting on this machine's host, as its whole snapshot says:
    // a list still being read may be missing the busy session, and one with a session the app
    // could not fully read may have it wrong (#446). Another machine's sessions are its own host's:
    // an update here restarts only this one.
    public bool Idle => HostDown || host.Sessions.Complete && !host.Sessions.Unsure && !host.Sessions.All.Any(Busy);

    bool IdleSince(DateTimeOffset now, TimeSpan span) => IdleSince(ref idleSince, now, span);

    bool IdleSince(ref DateTimeOffset? from, DateTimeOffset now, TimeSpan span)
    {
        if (!Idle) { from = null; }
        else { from ??= now; }
        return (HostDown || host.Sessions.Complete) && from is { } since && now - since >= span;
    }

    // Why the update goes ahead now, or null while it waits: an Update now at once, or at the next
    // quiet moment once the host sent it back; an Install a device pressed, at once;
    // or, unasked and set to Install between turns, a gap settled
    // for SettleFor. Neither a running turn nor a pending question holds an automatic install.
    string? GoAhead(bool asked, DateTimeOffset now, bool admitted = false)
    {
        if (Pending is null) { return null; }
        // An Update now goes at once: the person confirmed what
        // it goes over, and the host compares that with what is busy when it acts. Sent back to
        // wait by the host, it goes at the next quiet moment: no turn running and no question
        // waiting over a whole snapshot, settled for SettleFor.
        if (NowPress)
        {
            // An interrupted departure goes again at a quiet moment, never before a delivery retry is due.
            var retrying = interruptedDeparture == installRequest;
            if (retrying && DeliveryRetryAt(Pending, now) is not null) { return null; }
            if (!nowWaitsForQuiet && !retrying) { return "Update now was pressed on another device"; }
            if (IdleSince(now, SettleFor)) { return "Update now was pressed on another device, and no session here has a turn running or a question waiting"; }
            if (idleSince is not null) { Arm(now); }
            return null;
        }
        // A delivery-busy refusal (#6493) holds every install but Update now, admitted or not.
        if (DeliveryRetryAt(Pending, now) is not null) { return null; }
        // Once selected, session activity cannot revoke the install. A replacement snapshot still
        // has to be read in full, and current owner policy is checked below.
        if (admitted && !SessionsKnown) { return null; }
        if (asked && admitted) { return "another device asked for it"; }
        // A device's Install goes at once whatever the mode (owner, Dec 9, #6362): it never waits for
        // sessions or questions, which are re-attached after the update (#6504, #6496). Only a
        // snapshot still being read holds it, as SessionsUnread says, in the last look too.
        // Install between turns governs only what installs unasked.
        if (asked) { return host.Sessions.Complete && !host.Sessions.Unsure ? "another device asked for it" : null; }
        if (!BetweenTurns || InstallFailedLately(now) || LowDiskLately(now) || PolicyUnchecked || !InUpdateWindow(now)) { return null; }
        if (admitted) { return "it installs between turns and its install was already admitted"; }
        if (IdleSince(now, SettleFor)) { return "it installs between turns and no session here has a turn running or a question waiting"; }
        if (!Idle && AutomaticSessionHold() is null) { return "it installs between turns without waiting for a running turn or question"; }
        if (idleSince is not null) { Arm(now); }
        return null;
    }

    bool InstallFailedLately(DateTimeOffset now) => FailedRetryAt(now) is not null;

    // U9 (#6842): an automatic install deferred for low disk waits UpdateBackoff's doubling delay for that release before it
    // stages again, so it never copies the package at every poll. In memory only: nothing restarts on a deferral, and a
    // device's Install still tries at once.
    string? lowDiskRelease;
    int lowDiskDeferrals;
    DateTimeOffset? lowDiskUntil;

    bool LowDiskLately(DateTimeOffset now) => lowDiskRelease is not null && lowDiskRelease == Pending && lowDiskUntil > now;

    void DeferredForLowDisk(string? release)
    {
        lowDiskDeferrals = lowDiskRelease == release ? lowDiskDeferrals + 1 : 1;
        lowDiskRelease = release;
        lowDiskUntil = time.GetUtcNow() + UpdateBackoff.After(lowDiskDeferrals);
    }

    DateTimeOffset? DeliveryRetryAt(string release, DateTimeOffset now)
    {
        var retry = prefs().UpdateDeliveryRetry;
        if (retry is null || retry.Release != release || retry.Source != updater.SourceKey) { return null; }
        return retry.RetryAt > now ? retry.RetryAt : null;
    }

    void CapDeliveryRetry(DateTimeOffset now)
    {
        var retry = prefs().UpdateDeliveryRetry;
        // A backwards clock change must not postpone this retry forever.
        if (retry is not null && retry.RetryAt > now.AddMinutes(5))
        {
            save(prefs() with { UpdateDeliveryRetry = retry with { RetryAt = now.AddMinutes(5) } });
        }
    }

    // Bad-release protection here is stale or unreadable (#3307); unknown (null) holds nothing.
    bool PolicyUnchecked => updater.HaltPolicy is { Fresh: false };

    // A kept retry time beyond Cap (the clock moved back) is written back as Cap from now the first
    // time it is seen, so the deadline stays fixed and elapses instead of moving on every check.
    DateTimeOffset? FailedRetryAt(DateTimeOffset now)
    {
        var p = prefs();
        var capped = UpdateBackoff.Capped(p, now);
        if (!ReferenceEquals(capped, p)) { save(capped); }
        return UpdateBackoff.RetryAt(capped, now, Pending);
    }

    // A session went idle, or the snapshot was read again: set to Install between turns with a
    // release ready, or with an Update now waiting for a quiet moment, a gap starts, and the tick
    // is due once it has settled.
    void Gap()
    {
        if (Pending is null || !(BetweenTurns || (NowPress && (nowWaitsForQuiet || interruptedDeparture is not null))) || !Idle) { return; }
        var now = time.GetUtcNow();
        idleSince ??= now;
        Arm(now);
    }

    void Arm(DateTimeOffset now)
    {
        if (idleSince is not { } since) { return; }
        // Already settled and still not installed (refused, say): the next minute's tick looks
        // again, rather than a tick that arms another at once.
        var left = since + SettleFor - now;
        if (left <= TimeSpan.Zero) { return; }
        lock (settleGate)
        {
            settle?.Dispose();
            var gen = clockGen;
            settle = time.CreateTimer(_ => ui.Post(() => Ticks(gen)), null, left, Timeout.InfiniteTimeSpan);
        }
    }

    string? Asked(UpdateAskKind kind)
    {
        lock (asks) { return kind == UpdateAskKind.Install ? installRequest : checkRequest; }
    }

    // #8992: the minute tick, on the updater's own clock (a thread pool timer posted to the UI) rather than a XAML DispatcherTimer,
    // which stopped for hours after a layout cycle the app survived, so an install's restart could end the updates until the next.
    public static readonly TimeSpan TickEvery = TimeSpan.FromMinutes(1);
    ITimer? clock;
    int clockGen;

    public void StartClock()
    {
        lock (settleGate)
        {
            var gen = clockGen;
            clock ??= time.CreateTimer(_ => ui.Post(() => Ticks(gen)), null, TickEvery, TickEvery);
        }
    }

    public void StopClock()
    {
        lock (settleGate) { clock?.Dispose(); clock = null; clockGen++; }
    }

    // Disposing a timer does not retract a tick it already posted to a busy UI thread, so StopClock (Quit) voids those
    // by generation. Both run on the UI thread, so no tick starts between this check and Quit's StopClock.
    void Ticks(int gen)
    {
        lock (settleGate) { if (gen != clockGen) { return; } }
        _ = TickAsync();
    }

    // The app calls this on start and every minute, and a press from another device at once.
    // Checks when one is due, and installs when it may. A press arriving while a tick runs gets
    // another straight after it.
    public async Task TickAsync()
    {
        if (!work.Wait(0)) { Volatile.Write(ref again, 1); return; }
        try
        {
            do
            {
                Volatile.Write(ref again, 0);
                await TickOnceAsync();
            }
            while (Volatile.Read(ref again) == 1);
            await HealHostAsync();
        }
        finally { work.Release(); }
        // One that arrived between the last look and letting go.
        if (Volatile.Read(ref again) == 1) { await TickAsync(); }
    }

    // #2869 (owner, "Yes, at a quiet moment"): the app newer than its OWN host, whose files for the app's
    // release are already installed beside it, restarts that host onto them once quiet. The old host
    // outlived an update (four test machines ran app 0.1.7845 over hosts on 0.1.7684, and "Check for updates"
    // said up to date). Not an install: no release is downloaded, nothing stops but the host's own
    // restart (host.restart: it ends with code 75 once fully stopped, and the launcher starts the
    // replacement from current\), and Restart to update is unchanged. Only this machine's host, over its
    // own pipe, is ever restarted: never one reached through the relay. The decision is
    // VersionSkewHeal.Decide with the installed files' release as the package it needs: a Heal, and the
    // host the older, goes ahead once the usual quiet moment (no turn running, no question waiting, over
    // a whole snapshot, settled for SettleFor) has come; once for a release, and a restart that fails
    // backs off as Decide says (an hour at most), and one that answers is the one for that release.
    // The halt policy still holds it, as it holds an install between turns: a stale policy, or the
    // app's release halted; and "Download updates automatically" off, which is the person's word that nothing
    // happens unasked. The host answered the restart but stays old: it is not asked again until the app restarts
    // (what is remembered is this run's), since the files are then not what they were read as.
    public static readonly TimeSpan HealConfirmWithin = TimeSpan.FromMinutes(2);

    // Restarts that failed (the host did not answer, or refused) before it is left to the person for this release.
    public const int HealAttemptsMax = 3;

    // The release of the host files installed beside the app (current\), read at the call; null when
    // they can't be read. A test says it.
    public Func<string?>? InstalledHostVersion { get; init; }

    string? HostFilesRelease()
    {
        try
        {
            if (InstalledHostVersion is { } read) { return read(); }
            var exe = manager.Layout.HostExe;
            return File.Exists(exe) && System.Diagnostics.FileVersionInfo.GetVersionInfo(exe) is var info ? info.ProductVersion ?? info.FileVersion : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    string? healApp;
    string? healSentFor;
    DateTimeOffset? healSentAt, healLast;
    int healFailures;
    bool healSaid;
    // The heal's own quiet moment: an install's (idleSince) is cleared by every tick that refuses, as one with downloads
    // off does, and a slot switch is owed whatever that setting (#7819).
    DateTimeOffset? healIdleSince;
    // A slot switch that stopped the host but could not start it again: the start is owed, and tried again (with the
    // same attempts and backoff) without a connected host, which the heal otherwise needs, rather than leaving it down.
    string? healStartOwed;
    // The manager's stop count after the switch's own stop: a stop since is someone's, and ends what is owed.
    int healOwedStops;
    // When an older host that refuses this app was first seen with sessions not quiet; the wait for them is bounded.
    DateTimeOffset? handoverSince;
    public static readonly TimeSpan HandoverQuietWithin = TimeSpan.FromMinutes(10);

    async Task HealHostAsync()
    {
        try
        {
            var now = time.GetUtcNow();
            // A release waiting (an install in progress is one: Pending is cleared only after it ends), an install
            // Settings began through the host manager, or one a press has claimed: those paths restart the host.
            if (Pending is not null || manager.UpdateUnderWay || Volatile.Read(ref claimed) == 1) { return; }
            if (healStartOwed is { } owed)
            {
                if (host.State == LinkState.Connected || owed != updater.InstalledVersion || manager.Stops != healOwedStops) { healStartOwed = null; }
                else { await StartOwedAsync(owed, now); return; }
            }
            // #7819: a slot install leaves the host running (KeepsHostRunning), so moving it onto the installed slot is the
            // rest of that install, not an unasked restart: neither "Download updates automatically" nor the update window
            // holds it, only the quiet moment below.
            var slots = updater.KeepsHostRunning;
            // "Download updates automatically" off: nothing happens unasked, and this is unasked.
            if (!slots && !prefs().AutoUpdate) { return; }
            // Unasked, so only inside the update window (#4468), as an install between turns.
            if (!slots && !InUpdateWindow(now)) { return; }
            if (updater.InstalledVersion is not { } app) { return; }
            // #8338: a host cut before #8339 takes only the app in its own folder for its app. To the app of a new slot it
            // answers hello as it would any local caller, without the host capability (LocalApi's hello, v0.1.15178): the
            // link connects and sessions are read, but no host status comes with it, and its stop is refused. Its status
            // is still a read any caller may make, and the link has it once ReattachAsync has asked (below, each tick).
            var refusing = slots && host.State == LinkState.Connected && host.Hello is { } said && !said.Capabilities.Contains(HostOps.Capability);
            if (!refusing) { handoverSince = null; }
            if (host.State != LinkState.Connected || host.Status?.Version is not { } running) { return; }
            if (healApp != app) { (healApp, healSentFor, healSentAt, healLast, healFailures, healSaid) = (app, null, null, null, 0, false); }
            var identity = UpdateVersions.Identity(app);
            if (PolicyUnchecked || (identity is not null && updater.HaltPolicy?.Policy?.Halted?.Contains(identity, StringComparer.Ordinal) == true)) { return; }
            var decision = VersionSkewHeal.Decide(app, running, HostFilesRelease(), healFailures, healLast, now);
            if (decision.Kind == SkewHealKind.Converged) { (healSentFor, healSentAt, healLast, healFailures, healSaid) = (null, null, null, 0, false); return; }
            // Only the host older than the app: a newer host is the app that is behind, which is not this.
            // The files are the APP's release, exactly: newer files are a release nothing here chose to run.
            if (decision.Kind != SkewHealKind.Heal || !string.Equals(decision.Target, identity, StringComparison.OrdinalIgnoreCase)
                || UpdateVersions.Identity(running) is not { } hostRelease
                || !ReleaseVersions.TryRun(hostRelease, out var hostRun) || identity is null || !ReleaseVersions.TryRun(identity, out var appRun) || hostRun >= appRun) { return; }
            // Asked once for this release, and the host answered: that is the one restart. If it still runs the old
            // release after HealConfirmWithin the files are not what they were read as, and asking again would
            // only loop: said once, and left for the person (the banner still says it).
            if (healSentFor == decision.Target && healSentAt is { } sent)
            {
                if (now - sent >= HealConfirmWithin && !healSaid)
                {
                    healSaid = true;
                    log($"auto-update: the host still runs {running} after it was restarted onto {decision.Target}; not restarting it again for this release");
                }
                return;
            }
            if (healFailures >= HealAttemptsMax)
            {
                if (!healSaid) { healSaid = true; log($"auto-update: the host restart onto {app} failed {healFailures} times; giving up for this release (the banner still says it)"); }
                return;
            }
            if (!IdleSince(ref healIdleSince, now, SettleFor))
            {
                if (!refusing) { return; }
                // The host cannot be asked whether a delivery is under way (its stop is refused), and ending its task ends it
                // hard. Its sessions are read, though, so their quiet moment is waited for, but not for ever: an update that
                // never came was the fault. A list not whole, or not sure of a session, is when a turn may be under way
                // unseen: it is waited on as long, and only a whole, sure, idle list moves the host sooner.
                var sees = host.Sessions.Complete && !host.Sessions.Unsure;
                if (now - (handoverSince ??= now) < HandoverQuietWithin) { return; }
                log(sees ? $"auto-update: the older host's sessions were not quiet for {HandoverQuietWithin.TotalMinutes:0} min; moving it now"
                    : "auto-update: could not see the old host's sessions; moving it now");
            }
            log(slots ? $"auto-update: this app runs {app} from its slot and its host {running}: switching the host onto the slot (stopped, then started through the stable entry)"
                : $"auto-update: this app runs {app} and its host {running}, whose files for {app} are installed: restarting the host onto them (no install)");
            (healSentFor, healSentAt) = (decision.Target, now);
            var started = time.GetTimestamp();
            var stopsBefore = manager.Stops;
            try
            {
                // A slot switch: host.restart (75) would have a legacy launcher start the old host again from its own folder
                // (#7819). Stopped by the marker, its launcher ends with it, and the start goes through the root alias, which
                // resolves the active slot (a restart, as HostManager.RestartAsync).
                // A stop someone pressed while this one waited (a usage probe) is theirs: nothing is started over it.
                if (slots)
                {
                    try { await manager.StopAsync(); }
                    // The older host does not take this app for its own: moved through its sign-in task instead, once (#8338).
                    catch (HostRefusedException e) when (HostManager.RefusedTheCaller(e.Message))
                    {
                        var (outcome, detail) = await manager.HandOverAsync(e.Message, app);
                        if (outcome == SlotHandover.NotThisCase) { throw; }
                        // Not asked again for this release either way (healSentFor, above): moved, or left to the person with
                        // what to run, which is the one thing said about it. A host left down is owed its start, tried again
                        // with the usual attempts and backoff (StartOwedAsync): the handover's record holds no start back.
                        // The wait for quiet starts over for anything tried after this.
                        handoverSince = null;
                        if (outcome != SlotHandover.Done) { healSaid = true; }
                        if (outcome == SlotHandover.HostDown) { (healStartOwed, healOwedStops, healLast, healFailures) = (app, manager.Stops, now, healFailures + 1); }
                        log($"auto-update: {detail}");
                        Journalled(UpdateStepCode.HostRestart, started, app, failure: outcome == SlotHandover.Done ? null : e);
                        return;
                    }
                    if (manager.Stops != stopsBefore + 1) { log($"auto-update: the host was stopped during the switch onto {app}; not starting it"); return; }
                    await manager.StartAsync();
                }
                else { await host.CallAsync(HostOps.Restart, timeout: TimeSpan.FromSeconds(10)); }
                Journalled(UpdateStepCode.HostRestart, started, app);
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
            {
                Journalled(UpdateStepCode.HostRestart, started, app, failure: e);
                (healSentFor, healSentAt, healLast, handoverSince) = (null, null, now, null);
                healFailures++;
                log($"auto-update: the host did not restart onto {app} ({e.Message}); not trying again for a while");
                // Owed only when the switch's stop was the one stop since: another's (a person's) is left as it is. Not decided by
                // a look now: a host still going after the stop can answer it, and the start then never came (#8229). One running
                // after all clears it once connected, and a start finds it running.
                if (slots && manager.Stops == stopsBefore + 1) { (healStartOwed, healOwedStops) = (app, stopsBefore + 1); }
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { log($"auto-update: the host restart check failed: {e.Message}"); }
    }

    async Task StartOwedAsync(string app, DateTimeOffset now)
    {
        if (healFailures >= HealAttemptsMax || (healLast is { } last && now < last + UpdateBackoff.After(healFailures))) { return; }
        var started = time.GetTimestamp();
        try
        {
            await manager.StartAsync();
            healStartOwed = null;
            Journalled(UpdateStepCode.HostRestart, started, app);
            log($"auto-update: the host stopped for the switch onto {app} is started again");
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            Journalled(UpdateStepCode.HostRestart, started, app, failure: e);
            (healLast, healFailures) = (now, healFailures + 1);
            log($"auto-update: the host stopped for the switch onto {app} did not start ({e.Message}); trying again later");
        }
    }

    (bool? WasOpen, InstallWindow Window, bool Open, bool Opened) ObserveWindow()
    {
        var wasOpen = observedWindowOpen;
        var window = Window;
        var observedAt = time.GetUtcNow();
        var open = (window with { Held = false }).IsOpen(observedAt);
        DateOnly? windowDate = null;
        if (open && window.Start != window.End && window.Zone is { } zone)
        {
            // Sleep can skip the closed hours. An overnight window belongs to the date it opened,
            // not the next date after midnight; Any time has no daily opening.
            var local = TimeZoneInfo.ConvertTime(observedAt, zone).DateTime;
            windowDate = DateOnly.FromDateTime(local);
            if (window.Start > window.End && TimeOnly.FromDateTime(local) < window.End) { windowDate = windowDate.Value.AddDays(-1); }
        }
        var opened = open && (wasOpen != true || windowDate != observedWindowDate);
        observedWindowOpen = open;
        observedWindowDate = windowDate;
        if (opened || !BetweenTurns || Pending is null) { ResetStatusReadRetry(); }
        return (wasOpen, window, open, opened);
    }

    async Task TickOnceAsync()
    {
        var (wasOpen, window, open, opened) = ObserveWindow();
        var openingLogged = false;
        string? tickFailure = null;
        try
        {
            // Restart to update and Settings own their install, including its flag and press.
            if (installing || manager.UpdateUnderWay || Volatile.Read(ref claimed) == 1) { return; }
            CapDeliveryRetry(time.GetUtcNow());
            SourceMoved();
            HoldOverIfCheckedSince();
            if (updater.InstalledVersion is null)
            {
                Finish(ref installRequest, Asked(UpdateAskKind.Install), UpdateOutcome.Refused, NotInstalled, code: ManageReason.Unavailable);
                Finish(ref checkRequest, Asked(UpdateAskKind.Check), UpdateOutcome.Refused, NotInstalled);
            }
            // An install asked for is refused now, rather than after the download and the wait,
            // if it could never go ahead: the host gone, or another profile running from here.
            string? install;
            lock (asks)
            {
                install = installRequest is { } request && (installVetted != request || installNeedsRevet || acceptedHostFailure is not null) ? request : null;
                installVetted = installRequest;
            }
            if (install is not null)
            {
                try
                {
                    if (await VetAsync(asked: true) is ({ } refused, var code)) { Finish(ref installRequest, install, UpdateOutcome.Refused, refused, code: code); }
                }
                // Only the install waits: a pending Check and background download still progress.
                catch (StatusReadDeferredException) { Changed(); }
                // Another press came while this one was looked at: it is looked at first, by the
                // tick queued for it, before anything is downloaded for it.
                if (Asked(UpdateAskKind.Install) is { } replaced && replaced != install) { return; }
            }
            var asked = Asked(UpdateAskKind.Install) is not null;
            if (host.State == LinkState.Connected) { hostDown = false; }
            var why = WhyNot(asked);
            // The link to the host lost: tried again (its status asked for, or the link made again
            // when the host answers on its pipe) before refusing again, so a link that went stale
            // is not left so for good (#800). A host that does not answer is started, unless
            // someone stopped it (#7795).
            if (why == HostGone || HostDown)
            {
                await ReattachAsync();
                why = WhyNot(asked);
            }
            // Nothing is checked for when the person turned downloads off (or this is a development
            // copy), unless a device asked for a check. The machine's own refusals (the host gone,
            // another profile running) never stop checks and downloads: a release found behind one
            // is downloaded and offered, rather than held silently (#800).
            if (why is not null && Chosen(why) && Asked(UpdateAskKind.Check) is null) { Refused(why); idleSince = null; Changed(); return; }
            var now = time.GetUtcNow();
            IdleSince(now, SettleFor);
            // An interruption is tried again only after CheckAgainAfter, its holds and press kept.
            if (interruptedRetryAt is { } retryAt && now < retryAt) { HoldOver(); Changed(); return; }
            // A check or download that lost the network, after its saved, jittered wait (#6525).
            if (prefs().UpdateInstallPress is { RetryAt: { } networkAt } kept && kept.Request == Asked(UpdateAskKind.Install))
            {
                if (now < networkAt && networkAt - now <= NetworkRetryAtMost * 1.25) { HoldOver(); Changed(); return; }
                save(prefs() with { UpdateInstallPress = kept with { RetryAt = null } });
                // A fresh check, never the failure cached before (a clock moved back makes it look recent).
                (checkNow, lastCheckAt, lastCheckFailed) = (true, null, null);
            }
            // Held off by discovery or the feed's rate limit: due at the hold's end, however recently a press was
            // answered with it, and the hold over then (rateLimited still doubles the next one);
            // otherwise every CheckEvery.
            bool checkDue;
            var discoveryDue = false;
            if (checksHeldUntil is { } heldUntil)
            {
                checkDue = now >= heldUntil;
                discoveryDue = checkDue && discoveryHeld;
                // Its cached failure goes with it: answered from that, the check at the hold's end
                // (a reset under CheckAgainAfter away) never reached the feed, and the next waited
                // CheckEvery more.
                if (checkDue) { (checksHeldUntil, checksHeld, discoveryHeld, lastCheckAt, lastCheckFailed) = (null, null, false, null, null); }
            }
            // Or one put off while a download or an install was under way: a newer release is looked for as soon as it ends.
            else { checkDue = checkedAt is null || now - checkedAt >= (hostFailed ? CheckAfterFailedHost : CheckEvery) || updater.CheckDeferred; }
            if (!checkDue) { checkDue = await PolledAsync(now); }
            if (checkNow || checkDue)
            {
                var previous = (At: checkedAt, Copy: updater.DiscoveredAt, Probed: relayChanged && !checkNow);
                checkNow = false;
                checkedAt = now;
                await CheckAsync(now, discoveryDue);
                // A rejected relay refresh answered by the old shared copy must not postpone the reminder.
                if (previous.Probed && previous.Copy is not null && updater.DiscoveredAt == previous.Copy) { checkedAt = previous.At; }
            }
            // A download that failed is tried again as soon as its hold ends (ObservedUpdater),
            // rather than at the next check, without asking the feed again (#530).
            else if (updater.Found is { } found && updater.Ready != found && updater.RetryAt is { } retry && now >= retry)
            {
                await DownloadAsync(Asked(UpdateAskKind.Check), Asked(UpdateAskKind.Install), found);
                if (updater.Ready == found) { Downloaded(found); }
                Changed();
            }
            // A transient recheck kept the accepted install and its target, but did not confirm
            // them. No host is stopped until discovery can complete that check.
            if (discoveryHeld) { Changed(); return; }
            // A connected host whose sessions are still not read in full holds a device's Install
            // as the machine's refusal, told as one, though the press stays queued (#800).
            // Not an Update now: the host compares what is busy with the confirmation when it acts,
            // and a machine it can't read sends the press back to wait (unknown).
            if (why is null && asked && !NowPress && Pending is not null && !host.Sessions.Complete) { why = SessionsUnread; }
            now = time.GetUtcNow();
            if (Held is null) { foundAt = null; }
            else { foundAt ??= now; }
            // Waited past WaitAtMost with nothing refusing so far: the machine is asked whether
            // anything else keeps it from the person (another profile running from here, which
            // Restart to update would refuse, or the host's status unreadable), as it is before any
            // install. Asked every minute while that refusal lasts, so its end is seen, and
            // otherwise every CheckEvery: a release simply waiting for Restart is no refusal.
            if (!asked && statusReadRetryAt is not null && BetweenTurns && InUpdateWindow(now))
            {
                why = await WhyNotNowAsync();
            }
            else if (why is null && !asked && Held is not null && foundAt is not null && now - WaitFrom(now) >= WaitAtMost
                && (!BetweenTurns || InUpdateWindow(now))
                && (lastWhyNot is not null || probedAt is not { } probed || now - probed >= CheckEvery))
            {
                probedAt = now;
                why = await WhyNotNowAsync();
            }
            if (Refused(why)) { idleSince = null; Changed(); return; }
            // Set to Restart to update nothing installs by itself (#516): only an Install a device
            // pressed goes ahead here, and Restart to update at this machine (RestartToUpdateAsync).
            // Set to Install between turns, a gap does, or a running turn or question (GoAhead).
            // No longer going ahead (a session busy again): what holds it is that, not a probe from
            // before (#238).
            var pressed = Asked(UpdateAskKind.Install);
            asked = pressed is not null;
            if (GoAhead(asked, time.GetUtcNow()) is not { } because) { lastProbe = null; HoldOver(); Changed(); return; }
            // Settings shares the updater: a check there, or a change of feed, may have replaced
            // the release downloaded here. Then it is found and downloaded again first.
            if (Stale()) { return; }
            // Asked again now: the host still there (its own status, not the last report) and no
            // other profile's app or host running from the package.
            var (whyNow, codeNow) = await VetAsync(pressed is not null);
            if (Refused(whyNow))
            {
                Finish(ref installRequest, pressed, UpdateOutcome.Refused, lastWhyNot, code: codeNow);
                return;
            }
            // Those took time: the press replaced or ended, or the host gone, meanwhile, counts too.
            if (Asked(UpdateAskKind.Install) != pressed) { return; }
            asked = pressed is not null;
            if (Refused(WhyNot(asked))) { return; }
            if (GoAhead(asked, time.GetUtcNow(), admitted: true) is null) { HoldOver(); Changed(); return; }
            // And Settings may have checked, or changed the feed, meanwhile (WhyNot itself reads the
            // feed): still the release downloaded, or nothing is stopped. Should it change even
            // while the host stops, ApplyAndRestart refuses it and the host is started again.
            if (Stale()) { return; }
            // And not while a usage probe tied to the host is running or in its grace (#238): the
            // host would be stopped under it. The host starts no new one while this is asked
            // every tick; the install goes ahead at the first tick after it is done, if still due.
            if (await ProbeBusyAsync() is { } probe)
            {
                if (probe != lastProbe) { log($"auto-update: waiting to install {Pending}: {probe}"); }
                lastProbe = probe;
                // An Update now waits in usage-check, a hold of its own that spends no restart slot
                // and touches no lease, for at most UsageCheckAtMost from when it began (a new press
                // replacing it there keeps that start), then ends refused usage-check.
                if (NowPress)
                {
                    var at = time.GetUtcNow();
                    string? request;
                    DateTimeOffset since;
                    lock (asks)
                    {
                        request = installRequest;
                        since = usageHoldSince ??= at;
                        nowWaiting = UpdateWaitingCode.UsageCheck;
                    }
                    if (at - since >= UsageCheckAtMost) { Finish(ref installRequest, request, UpdateOutcome.Refused, UsageCheckHeld, code: UpdateCode.UsageCheck); }
                }
                Changed();
                return;
            }
            lastProbe = null;
            // The hold over: what is busy is compared with the confirmation again, by the host when
            // it is asked to leave (below), before the lease.
            HoldOver();
            // Asking took time too (up to its call timeout): the same checks again, as of now. The
            // press they are made for is the one carried out: should another replace it while they
            // are made, the tick queued for it looks again, so an Install never goes at once as an
            // Update now does, nor an Update now without its departure.
            string? go;
            UpdateNowAsk? goNow;
            lock (asks) { (go, goNow) = (installRequest, installNow); }
            if (go != pressed) { return; }
            asked = go is not null;
            if (Refused(WhyNot(asked)) || GoAhead(asked, time.GetUtcNow(), admitted: true) is null || Stale()) { return; }
            lock (asks) { if (installRequest != go || installNow != goNow) { return; } }
            // The person's Restart to update may have begun while those were asked: one install at
            // a time, claimed as Restart to update claims it.
            if (installing || manager.UpdateUnderWay || Interlocked.Exchange(ref claimed, 1) == 1) { return; }
            try
            {
                // From here no check or download replaces the package: a check under way finishes first, and if it
                // did replace it the install is not begun, as before (Stale), then the newer one is offered.
                using var applying = await updater.ApplyingAsync();
                if (Stale()) { return; }
                if (goNow is not null) { await DepartAsync(because, LogInstalling); }
                else { await InstallAsync(because, (go, false), beforeHandoff: LogInstalling); }
            }
            finally { Volatile.Write(ref claimed, 0); }
        }
        catch (Exception e) when (InternalCancellation(e)) { RetryInterrupted(e); }
        catch (StatusReadDeferredException) { Changed(); }
        // A check that cannot reach the network, a download cut off: tried again at the next check.
        // InstallAsync handles its own failures, so the installing flag is not this catch's.
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            // Said once, not at every press answered with the same failure.
            tickFailure = e.Message;
            if (e.Message != lastFailure) { log($"auto-update: {e.Message}"); }
            lastFailure = e.Message;
            checkedAt = time.GetUtcNow();
            if (networkKept is { } kept) { networkKept = null; RetryNetwork(kept, e); }
            Changed();
        }
        finally
        {
            if (Pending is { } staged)
            {
                var reason = tickFailure ?? (manager.UpdateUnderWay || Volatile.Read(ref claimed) == 1 ? "another install is already under way" : null)
                    ?? StatusRetryWaiting ?? WhyNot(Asked(UpdateAskKind.Install) is not null) ?? lastWhyNot ?? lastProbe
                    ?? (Asked(UpdateAskKind.Install) is not null ? Busyness() : !BetweenTurns ? WaitsForRestart : PolicyUnchecked ? PolicyHold
                        : FailedRetryAt(time.GetUtcNow()) is not null ? "a failed install is backing off" : Busyness());
                var decision = installing ? $"installing {staged}" : $"not installing {staged}: {reason}";
                if (!openingLogged && (opened || (!open && wasOpen == true)))
                {
                    log($"auto-update: update window {(open ? "opened" : "closed")} ({window.Label}): {(open ? decision : windowDecision ?? decision)}");
                }
                if (open) { windowDecision = decision; }
            }
        }

        void LogInstalling()
        {
            var current = ObserveWindow();
            opened |= current.Opened;
            if (current.Open || current.WasOpen == true) { windowDecision = $"installing {Pending}"; }
            if (opened && !openingLogged)
            {
                log($"auto-update: update window opened ({window.Label}): {windowDecision}");
                openingLogged = true;
            }
            if (!current.Open && current.WasOpen == true) { log($"auto-update: update window closed ({current.Window.Label}): {windowDecision}"); }
        }
    }

    // Keep a relay change pending until a full check succeeds, retrying at most every PollEvery.
    async Task<bool> PolledAsync(DateTimeOffset now)
    {
        if (checkedAt is null || polledAt is { } at && now >= at && now - at < PollEvery) { return false; }
        polledAt = now;
        try
        {
            var probe = await updater.ProbeAsync();
            relayChanged |= probe?.Changed == true || probe is { } seen && (updater.CheckIncomplete || seen.RetryCheck) && !(checksHeldUntil is { } until && now < until);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { log($"auto-update: relay probe failed ({e.GetType().Name})"); }
        return relayChanged;
    }

    async Task CheckAsync(DateTimeOffset now, bool discoveryDue)
    {
        // The presses this check answers; any that come while it runs get a check of their own.
        var check = Asked(UpdateAskKind.Check);
        var install = Asked(UpdateAskKind.Install);
        var waitingForFeed = false;
        string? found;
        try
        {
            // Retry the known download, except when discovery's held recheck is now due.
            if (!discoveryDue && install is not null && updater.RetryAt is not null && updater.Found is { } retry)
            {
                found = retry;
            }
            // A check a moment ago answers: its release, or its failure, unless one from Settings
            // has succeeded since, or the relay's list has moved since.
            else if (!relayChanged && lastCheckAt is { } at && lastCheckSource == updater.Source && now >= at && now - at < CheckAgainAfter)
            {
                if (lastCheckFailed is { } failed && !(updater.CheckedAt >= at))
                {
                    waitingForFeed = checksHeldUntil is { } held && now < held;
                    throw new InvalidOperationException(failed);
                }
                found = updater.Found;
            }
            else
            {
                // A changed relay may refresh its list; discovery still enforces GitHub's shared backoff.
                if (!relayChanged && checksHeldUntil is { } until && now < until)
                {
                    waitingForFeed = true;
                    throw new InvalidOperationException(checksHeld);
                }
                var from = updater.Source;
                var (changed, copy) = (relayChanged, updater.DiscoveredAt);
                polledAt = now;
                var checkStarted = time.GetTimestamp();
                try
                {
                    found = await updater.CheckAsync();
                    relayChanged = changed && updater.CheckDeferred;
                    Journalled(UpdateStepCode.Check, checkStarted, found);
                }
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
                {
                    var held = CheckHeld(e, out var retryAt, out var limited);
                    // Only the feed's rate limit refused the check; a held discovery failure (TLS, unreachable) failed it.
                    Journalled(UpdateStepCode.Check, checkStarted, null, held && limited ? JournalOutcome.Refused : null, e);
                    if (held)
                    {
                        relayChanged = false;
                        waitingForFeed = true;
                        var heldFor = HoldChecks(now, retryAt, e.Message, limited);
                        (lastCheckAt, lastCheckFailed, lastCheckSource) = (now, heldFor, from);
                        throw new InvalidOperationException(heldFor, e);
                    }
                    relayChanged |= updater.Source == from && updater.DiscoveredAt is { } adopted && adopted != copy;
                    (lastCheckAt, lastCheckFailed, lastCheckSource) = (now, e.Message, from);
                    throw;
                }
                if (checksHeldUntil is null || updater.CheckedAsOf > heldAt) { (rateLimited, checksHeldUntil, checksHeld, discoveryHeld) = (0, null, null, false); }
                // As of when it was asked: a press after that, a minute on, asks again.
                (lastCheckAt, lastCheckFailed, lastCheckSource) = (now, null, from);
            }
            // An explicit Install retries once; Checks and background work keep the download hold.
            if (found is not null && updater.Ready != found) { await DownloadAsync(check, install, found); }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException) && !InternalCancellation(e))
        {
            var outcome = checksHeldUntil is { } until && now < until && KnownCurrent(prefs().LastUpdate) ? UpdateOutcome.Refused : UpdateOutcome.Failed;
            Finish(ref checkRequest, check, outcome, e.Message);
            if (!waitingForFeed && !KeptForNetwork(e, install)) { Finish(ref installRequest, install, outcome, e.Message); }
            throw;
        }
        if (found is not null) { Downloaded(found); }
        // A check asked for ends here: what it found is in the state (Available). Nothing newer
        // ends an install asked for too, and a release found before (on a feed since changed, or
        // a pre-release since turned off) is no longer one to offer.
        if (found is null)
        {
            Pending = null;
            Finish(ref checkRequest, check, UpdateOutcome.Current, null);
            Finish(ref installRequest, install, UpdateOutcome.Current, null);
        }
        else
        {
            lock (asks) { if (checkRequest == check) { checkRequest = null; } }
            Keep();
        }
        Changed();
    }

    async Task DownloadAsync(string? check, string? install, string to)
    {
        var started = time.GetTimestamp();
        try { await updater.DownloadAsync(_ => { }, retryRelease: install is not null ? to : null); Journalled(UpdateStepCode.Download, started, to); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException) && !InternalCancellation(e))
        {
            Journalled(UpdateStepCode.Download, started, to, failure: e);
            Finish(ref checkRequest, check, UpdateOutcome.Failed, e.Message, to, step: "downloading");
            if (!KeptForNetwork(e, install)) { Finish(ref installRequest, install, UpdateOutcome.Failed, e.Message, to, step: "downloading"); }
            throw;
        }
    }

    // A connection that failed or timed out (#6525; an HTTP timeout is still a failure, logged, not
    // an interruption): the accepted install keeps its press and its release, the old version stays,
    // and its check and download are tried again by themselves after a wait doubling from
    // NetworkRetryFirst to NetworkRetryAtMost, plus up to a quarter more at random, saved with the
    // press so a restart keeps it. A refusal, a status, TLS, a mismatch or a halt still ends it.
    public static readonly TimeSpan NetworkRetryFirst = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan NetworkRetryAtMost = CheckEvery;
    public Func<double> Jitter { get; init; } = Random.Shared.NextDouble;
    string? networkKept;

    internal static bool Transient(Exception error)
    {
        if (UpdatePackageTlsException.IsTls(error) || InternalCancellation(error)) { return false; }
        for (var e = error; e is not null; e = e.InnerException)
        {
            if (e is HttpRequestException { StatusCode: not null } or PackageMismatchException or ReleaseDiscoveryException) { return false; }
            if (e is System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException
                || e is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError }) { return true; }
        }
        return false;
    }

    bool KeptForNetwork(Exception e, string? install)
    {
        if (install is null || !Transient(e)) { return false; }
        networkKept = install;
        return true;
    }

    void RetryNetwork(string request, Exception e)
    {
        var p = prefs();
        if (p.UpdateInstallPress is not { } press || press.Request != request || Asked(UpdateAskKind.Install) != request) { return; }
        var retries = Math.Min(press.Retries, 16) + 1;
        var wait = TimeSpan.FromTicks(Math.Min(NetworkRetryAtMost.Ticks, NetworkRetryFirst.Ticks << Math.Min(retries - 1, 8)));
        var at = time.GetUtcNow() + wait + wait / 4 * Math.Clamp(Jitter(), 0, 1);
        try { save(p with { UpdateInstallPress = press with { RetryAt = at, Retries = retries } }); }
        catch (Exception store) when (store is IOException or UnauthorizedAccessException) { log($"auto-update: the network retry was not saved ({store.GetType().Name})"); }
        log($"auto-update: the accepted install is kept after a network failure ({e.GetType().Name}); trying again at {at.ToUniversalTime():O} UTC");
    }

    // Durable owners keep probes alive without this RPC. Legacy hosts still need a hold; only an
    // older host's "unknown op" counts as nothing to wait for because it runs no such probe.
    async Task<string?> ProbeBusyAsync()
    {
        if (manager.InstallationOwnsProbes()) { return null; }
        // A host confirmed down (#7795) has no probe to hold and cannot be asked.
        if (HostDown) { return null; }
        try
        {
            var held = await host.CallAsync<ProbeHoldResult>(HostOps.ProbeHold, timeout: TimeSpan.FromSeconds(10));
            return held.Busy ? held.Why ?? "a usage probe on the host is finishing" : null;
        }
        catch (HostErrorException e) when (e.Message.StartsWith($"unknown op {HostOps.ProbeHold}", StringComparison.Ordinal)) { return null; }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            return $"the host could not say whether a usage probe it started is still finishing: {e.Message}";
        }
    }

    async Task<string?> WhyNotNowAsync(bool asked = false) => (await VetAsync(asked)).Why;

    sealed class StatusReadDeferredException : Exception { }

    void ResetStatusReadRetry() => (statusReadFailures, statusReadRetryAt, statusReadExhaustedAt, statusReadFailure) = (0, null, null, null);

    (string? Why, string? Code) StatusReadFailed(string failure)
    {
        statusReadFailure = $"the host's status could not be read: {failure}";
        statusReadFailures++;
        if (statusReadFailures >= StatusReadAttempts)
        {
            statusReadRetryAt = null;
            statusReadExhaustedAt = time.GetUtcNow();
            log($"auto-update: {statusReadFailure}; all {StatusReadAttempts} attempts exhausted{(Window.AllDay ? "" : " for this window")}");
            return (statusReadFailure, ManageReason.Unavailable);
        }
        var backoff = TimeSpan.FromMinutes(1 << (statusReadFailures - 1));
        statusReadRetryAt = time.GetUtcNow() + backoff;
        log($"auto-update: {statusReadFailure}; retrying in {backoff.TotalMinutes:0} minute(s){(Window.AllDay ? "" : " inside the update window")}");
        throw new StatusReadDeferredException();
    }

    bool DeferInstallForTpm(string? expected = null)
    {
        lock (asks)
        {
            if (installRequest is not { } request
                || expected is not null && expected != request
                || !(host.State == LinkState.Refused && host.StateDetail is { } detail && HostManager.TpmWaiting(detail)
                    || host.State == LinkState.Connecting && installTpmDeferred == request)) { return false; }
            installTpmDeferred = request;
            installNeedsRevet = true;
            return true;
        }
    }

    // A successful independent status read does not mean the main link has reconnected. Nor does a
    // link still Connected: the one whose read failed may not have seen its own closure yet.
    bool DeferInstallForReconnect(string? expected = null)
    {
        lock (asks)
        {
            if (installRequest is not { } request || installStatusRecovered != request
                || expected is not null && expected != request
                || host.State is not (LinkState.Connecting or LinkState.NotRunning)
                    && !(host.State == LinkState.Connected && host.ConnectionNumber == installStatusLostLink)) { return false; }
            installNeedsRevet = true;
            return true;
        }
    }

    async Task<HostStatus> ReadInstallStatusAsync(string? request)
    {
        var link = host.ConnectionNumber;
        try
        {
            var status = await host.CallAsync<HostStatus>(HostOps.Status, timeout: TimeSpan.FromSeconds(10));
            lock (asks) { installStatusLostLink = -1; }
            return status;
        }
        catch (Exception e) when (e is IOException and not LocalRefusedException or TimeoutException)
        {
            log($"update status: {e.GetType().Name}; reconciling on a fresh local pipe");
            var fresh = await manager.ReadStatusForUpdateAsync();
            lock (asks) { if (request is not null && installRequest == request) { (installStatusRecovered, installStatusLostLink) = (request, link); } }
            return fresh;
        }
    }

    // Why not now, with it as an Update now's code (UpdateResult.Code): another profile running from
    // this installation other-profile, a machine read-only for other devices now read-only, and
    // anything else (a development copy, the host gone or its status unreadable) unavailable.
    async Task<(string? Why, string? Code)> VetAsync(bool asked = false, bool local = false)
    {
        var retry = !asked && !local && BetweenTurns && Pending is not null;
        if (retry)
        {
            if (!InUpdateWindow(time.GetUtcNow())) { throw new StatusReadDeferredException(); }
            if (statusReadFailures >= StatusReadAttempts)
            {
                if (Window.AllDay && statusReadExhaustedAt is { } exhausted && time.GetUtcNow() - exhausted >= CheckEvery) { ResetStatusReadRetry(); }
                else { return (statusReadFailure, ManageReason.Unavailable); }
            }
            if (statusReadRetryAt is { } at && time.GetUtcNow() < at) { throw new StatusReadDeferredException(); }
            log($"auto-update: host status attempt {statusReadFailures + 1}/{StatusReadAttempts} for {Pending}");
        }
        // Confirmed down again before anything is installed without it: started meanwhile, or
        // stopped by someone (its marker), it is waited for as any other.
        if (HostDown && !asked && !local)
        {
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10), time);
            // Looked at again after the probe: a Stop written while it ran is kept too.
            if (manager.StopMarked || await manager.IsRunningAsync(bound.Token) || manager.StopMarked) { hostDown = false; }
            else { log("auto-update: the host is down and the app could not start it; the update installs without it"); }
        }
        if (WhyNot(asked || local) is { } why && !(local && why == HostGone))
        {
            if (asked && why == HostGone && (DeferInstallForTpm() || DeferInstallForReconnect()))
            {
                Refused(why);
                throw new StatusReadDeferredException();
            }
            if (asked && why == HostGone && RetainsAccepted(Asked(UpdateAskKind.Install))) { await ReattachAsync(); DeferAccepted(why); }
            if (retry && statusReadRetryAt is not null) { return StatusReadFailed(why); }
            return (why, ManageReason.Unavailable);
        }
        HostStatus? fresh = host.Status;
        var request = asked ? Asked(UpdateAskKind.Install) : null;
        if (host.State == LinkState.Connected)
        {
            try { fresh = await ReadInstallStatusAsync(request); }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException) && !InternalCancellation(e))
            {
                if (request is not null && DeferInstallForTpm(request))
                {
                    Refused(HostGone);
                    throw new StatusReadDeferredException();
                }
                if (retry) { return StatusReadFailed(e.Message); }
                if (asked && RetainsAccepted(request) && e is IOException or TimeoutException or HostNotRunningException or HostRestartedException or HostBusyException { StatusUnreadable: true })
                { DeferAccepted("the host's status could not be read"); }
                if (!local) { return ($"the host's status could not be read: {e.Message}", ManageReason.Unavailable); }
                log($"local update recovery: the host's status could not be refreshed: {e.Message}");
            }
            if (asked && accepted is { } a && Identity(a.Request, fresh) != a)
            { return ("the original account, relay, profile or machine changed after the update was accepted", ManageReason.Changed); }
            acceptedHostFailure = null;
            if (retry) { ResetStatusReadRetry(); }
        }
        // A press from another device is not carried out on a machine that has become read-only
        // for other devices since (an automatic update still is: the rule guards other devices).
        if (asked && fresh?.ReadOnly is { } readOnly) { return ($"this machine is read-only for other devices now: {readOnly}", ManageReason.ReadOnly); }
        if (await OthersInPackageAsync(fresh?.ProcessId) is { } others) { return (others, UpdateCode.OtherProfile); }
        if (request is not null && DeferInstallForReconnect(request))
        {
            Refused(HostGone);
            throw new StatusReadDeferredException();
        }
        return (null, null);
    }

    // Only transient host or status loss retains an accepted press. A TPM deferral seen for it
    // (#6586) or a host refusing the link outright ends it, as any other press.
    bool RetainsAccepted(string? request)
    {
        lock (asks)
        {
            return request is not null && accepted?.Request == request
                && !installNeedsRevet && installTpmDeferred is null && host.State != LinkState.Refused;
        }
    }

    void DeferAccepted(string why)
    {
        if (why != acceptedHostFailure) { log($"update: accepted press retained for host recovery: {why}"); }
        acceptedHostFailure = why;
        throw new StatusReadDeferredException();
    }

    // The source changed since this last looked (Include pre-releases, or feed.txt): what was
    // checked, failed, found or downloaded on the old one answers nothing for the new, so it goes, all together. Before
    // this, a device's Check within a minute of a check on the old source was answered from it
    // (nothing found, the old source's Found having been cleared) and its Install dropped.
    void SourceMoved()
    {
        var now = updater.Source;
        if (seenSource == now) { return; }
        seenSource = now;
        (relayChanged, polledAt) = (false, null);
        (lastCheckAt, lastCheckFailed, checkedAt, Pending) = (null, null, null, null);
        // A rate-limit hold is the old source's answer too (a feed.txt elsewhere has no such
        // limit); rateLimited stays, so a GitHub source that refuses again is held off longer.
        (checksHeldUntil, checksHeld, discoveryHeld) = (null, null, false);
        // The new source's release waits from when it is found.
        foundAt = null;
        ResetStatusReadRetry();
        log("auto-update: the update source changed; it is checked afresh");
    }

    bool Stale()
    {
        if (updater.Ready == Pending) { return false; }
        log($"auto-update: {Pending} is no longer the release downloaded; checking again");
        Pending = null;
        checkedAt = null;
        return true;
    }

    // A release downloaded: ready for the person, on the banner and in Settings. A newer one
    // downloaded while an older one waited takes its place.
    void Downloaded(string found)
    {
        // Only a package the updater has ready: a download Settings' newer find overtook can end
        // without it, and offering it would invite a restart that installs nothing.
        if (updater.Ready != found || found == Pending) { return; }
        Pending = found;
        ResetStatusReadRetry();
        hostFailed = false;
        log($"auto-update: {found} downloaded; it waits for Restart to update");
    }

    bool Refused(string? why)
    {
        var now = time.GetUtcNow();
        // Logged when it changes, and again every SayAgainAfter while it lasts: logged only when it
        // changed, a refusal that lasted ~20 h left one line (#800).
        if (why is not null && (why != lastWhyNot || saidAt is not { } said || now - said >= SayAgainAfter))
        {
            var link = why == HostGone ? $" (the app's link to it: {host.State}{(host.StateDetail is { } d ? $", {d}" : "")})" : "";
            log($"auto-update: not installing updates: {why}{link} (reason={RefusalCode(why)})");
            saidAt = now;
        }
        // The machine no longer refusing: ReturnGrace before the held-update reminder.
        if (why is null && lastWhyNot is { } before && !Chosen(before)) { returnedAt = now; }
        lastWhyNot = why;
        if (why is null) { saidAt = null; }
        if (why != HostGone && !HostDown) { (reattachAt, reattachWait) = (null, ReattachFirst); }
        if (why is not null && Chosen(why)) { allowedSince = null; }
        else { allowedSince ??= now; }
        // Not forgotten when the refusal lifts for a moment: a link that flaps tells the owner no
        // more than daily either.
        if (NeedsYou(now) is { } line && (neededYouAt is not { } told || now - told >= NeedsYouAgainAfter))
        {
            neededYouAt = now;
            log($"auto-update: {line}");
            Changed();
        }
        return why is not null;
    }

    // The app's link to its host is not up (or has no status): a connected link asked for the
    // host's status again; otherwise, when the host answers on its pipe, the link ended and made
    // again (HostConnection.Reconnect). A host that does not answer at all is started
    // (StartHostAsync), unless someone stopped it. At once, then backing off to ReattachAtMost
    // while it stays lost.
    async Task ReattachAsync()
    {
        var now = time.GetUtcNow();
        var left = Interlocked.Read(ref linkLeftConnecting);
        if (host.State != LinkState.Connecting || connectingSeen is { } before && before.Left != left) { connectingSeen = null; }
        if (host.State == LinkState.Connecting) { connectingSeen ??= (left, now); }
        if (reattachAt is { } at && now < at) { return; }
        reattachAt = now + reattachWait;
        reattachWait = reattachWait * 2 < ReattachAtMost ? reattachWait * 2 : ReattachAtMost;
        try
        {
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10), time);
            if (host.State == LinkState.Connected)
            {
                SayReattach("status", "the app's link to the host is connected but has no status from it; asked the host for its status again", now);
                await host.RefreshStatusAsync(bound.Token);
                return;
            }
            var link = $"{host.State}{(host.StateDetail is { } d ? $" ({d})" : "")}";
            if (await manager.IsRunningAsync(bound.Token))
            {
                // The link may have moved on while the host was asked: connected now, nothing to make again; a new attempt
                // since, its own grace from now.
                if (host.State == LinkState.Connected) { return; }
                var leftNow = Interlocked.Read(ref linkLeftConnecting);
                var after = time.GetUtcNow();
                if (host.State == LinkState.Connecting && (connectingSeen is not { } asked || asked.Left != leftNow)) { connectingSeen = (leftNow, after); }
                // A link still being made (the app's own start, or after a drop) is left its grace: ended at once, it cut
                // the app's start short and every reply under way with it (a dev machine, Dec 14). Asked again at once.
                if (host.State == LinkState.Connecting && connectingSeen is { } seen && after - seen.At < ConnectingGrace)
                {
                    (reattachAt, reattachWait) = (null, ReattachFirst);
                    SayReattach("waiting", "the app's link to the host is still being made; left to finish before it is made again", now);
                    return;
                }
                host.Reconnect();
                // The new attempt has its own grace.
                connectingSeen = null;
                SayReattach("reconnect", $"the host answers on its pipe, but the app's link to it is {link}; ended the link's attempt under way and started a new one", now);
                return;
            }
            await StartHostAsync(link, now);
        }
        catch (OperationCanceledException)
        {
            host.Reconnect();
            SayReattach("cancelled", "re-attaching to the host was cancelled; reconnecting to read the host's session list again", now);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            SayReattach("failed", $"re-attaching to the host failed: {e.Message}", now);
        }
    }

    // A host down with no stop marker (crashed past its launcher's retries, or exited for good) is
    // started through HostManager, under the marker's lock as every start is, so a Stop or an
    // update under way wins (#800 review). At most HostStartsAtMost in HostStartsWindow, spaced by
    // re-attaching's backoff; failed or used up, the host is down (HostDown), and said so.
    async Task StartHostAsync(string link, DateTimeOffset now)
    {
        if (manager.StopMarked || manager.UpdateUnderWay)
        {
            SayReattach("absent", $"the host does not answer on its pipe (the app's link to it: {link}); not starting it, as it was stopped", now);
            return;
        }
        while (hostStarts.TryPeek(out var first) && now - first >= HostStartsWindow) { hostStarts.Dequeue(); }
        if (hostStarts.Count >= HostStartsAtMost)
        {
            hostDown = true;
            SayReattach("down", $"the host does not answer on its pipe (the app's link to it: {link}) after the app started it {hostStarts.Count} times in a day; it stays down, and an update installs without it", now);
            return;
        }
        hostStarts.Enqueue(now);
        log($"auto-update: the host does not answer on its pipe (the app's link to it: {link}); starting it ({hostStarts.Count} of {HostStartsAtMost} in a day)");
        try
        {
            using var starting = new CancellationTokenSource(HostStartWait, time);
            await manager.StartUnlessStoppedAsync(starting.Token);
            log("auto-update: the host started");
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            hostDown = !manager.StopMarked && !manager.UpdateUnderWay;
            log($"auto-update: the host did not start: {e.Message}{(hostDown ? "; an update installs without it" : "")}");
        }
    }

    // Re-attaching's lines, each kind (what was done) no more than hourly, whatever the link's
    // state in it says.
    void SayReattach(string kind, string line, DateTimeOffset now)
    {
        if (reattachSaid.TryGetValue(kind, out var said) && now - said < SayAgainAfter) { return; }
        reattachSaid[kind] = now;
        log($"auto-update: {line}");
    }

    // Discovery's retry deadline, or a check the feed refused for its rate limit:
    // none until what it asked (Retry-After, X-RateLimit-Reset), or else twice the last hold, from
    // CheckEvery*2 up to CheckBackoffAtMost. Said to the devices once each time (State.Last),
    // unless a press is being answered, which ends with it.
    string HoldChecks(DateTimeOffset now, DateTimeOffset? retryAt, string failure, bool limited)
    {
        // A relay retry that re-reads the same active hold is not a new refusal.
        if (checksHeldUntil is { } held && now < held && retryAt == held && discoveryHeld == !limited && checksHeld is { } remembered) { return remembered; }
        if (limited) { rateLimited++; }
        var backoff = limited ? TimeSpan.FromTicks(CheckEvery.Ticks * (1L << Math.Min(rateLimited, 8))) : ReleaseDiscovery.FirstBackoff;
        var until = retryAt is { } r && r > now && r - now <= CheckHintAtMost ? r
            : now + (backoff < CheckBackoffAtMost ? backoff : CheckBackoffAtMost);
        checksHeldUntil = until;
        discoveryHeld = !limited;
        // Its end, not its start: only a check that succeeded after the refusal ends its hold
        // (Copilot, 31b83040). The shared updater now runs checks one at a time (ObservedUpdater),
        // so Settings' can no longer succeed while this one is under way.
        heldAt = time.GetUtcNow();
        log($"auto-update: checks held until {until.ToUniversalTime():O} UTC: {failure}");
        // Cached PWAs classify a held check by this prefix, not a protocol code.
        checksHeld = limited ? "the release feed's rate limit refused the check; checking again soon"
            : "the release list could not be checked; checking again soon";
        // Not over an outcome the devices may not have seen yet: the update just made (its first
        // check, right after the restart, is the likeliest to be refused) or a press answered.
        var last = prefs().LastUpdate;
        var unseen = last is { } l && (l.Outcome == UpdateOutcome.Updated || l.Request is not null) && now - l.At < NeedsYouAgainAfter;
        var current = KnownCurrent(last);
        if (!unseen && !current && Asked(UpdateAskKind.Check) is null && Asked(UpdateAskKind.Install) is null) { Remember(UpdateOutcome.Failed, checksHeld, null, null); }
        return checksHeld;
    }

    bool KnownCurrent(UpdateResult? last) => knownCurrent = Pending is null && updater.Found is null
        && (last?.Outcome == UpdateOutcome.Current || last?.Outcome == UpdateOutcome.Refused && (knownCurrent || updater.CheckedAt is not null));

    // A check that succeeded since the hold began (Settings', through the shared updater): the feed
    // answers again, so the hold, its cached failure and its backoff end, and the schedule runs on
    // from that check, rather than a press or the next check waiting out the old deadline (#934).
    // Only an answer as fresh as that: a copy older than the refusal (the machine's shared one, or
    // the CDN's, #927) says nothing about whether the feed answers now (Platform, 6711518771).
    void HoldOverIfCheckedSince()
    {
        if (checksHeldUntil is null || heldAt is not { } failed || updater.CheckedAt is not { } ok || ok <= failed
            || updater.CheckedAsOf is not { } fresh || fresh <= failed) { return; }
        (checksHeldUntil, checksHeld, heldAt, rateLimited, lastCheckFailed, discoveryHeld) = (null, null, null, 0, null, false);
        (lastCheckAt, checkedAt) = (ok, ok);
    }

    // Whether discovery or the feed's rate limit held a check, and until when.
    // GitHub's list comes through the machine's ReleaseDiscovery (#530), which says a limit as
    // Limited with when it will ask again: GitHub's reset when GitHub sent one, else its own
    // backoff (a minute, doubling to an hour), which every app and host on the machine keeps to, so
    // the hold here ends with it rather than telling the devices a second, different time. A 403 or
    // 429 straight from a feed (a release's releases.<channel>.json) counts too, a 403 only when it
    // says so: GitHub refuses other things with 403 too.
    static bool CheckHeld(Exception e, out DateTimeOffset? retryAt, out bool limited)
    {
        retryAt = null;
        limited = true;
        for (var x = e; x is not null; x = x.InnerException)
        {
            if (x is ReleaseDiscoveryException discovery) { (retryAt, limited) = (discovery.RetryAt, discovery.Limited); return true; }
            if (x is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }) { return true; }
            if (x is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden } && x.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)) { return true; }
        }
        return false;
    }

    // The person at this machine pressed Restart to update (the banner, or Settings): the release
    // downloaded is installed now. Never one it did not download, nor while another profile's app
    // or host runs from this installation (Update.exe would stop that too). confirm(warning) is
    // asked last, after every probe and just before the host stops, whenever a session here is
    // waiting on the person or has a turn running (WaitingOnYou): what was idle when they pressed
    // may not be by then. An Install a device pressed and not yet carried out is answered by it.
    // Null once the release has been handed to Velopack (which ends this process); NotNow if the
    // person chose not to; otherwise why it did not install, still on this version, host back.
    public async Task<string?> RestartToUpdateAsync(Func<string, Task<bool>>? confirm = null)
    {
        log("auto-update: manual Restart to update requested");
        if (Interlocked.Exchange(ref localRestart, 1) == 1) { return "an update is already being installed"; }
        lock (asks) { (localAttempt, localOrder) = (Guid.NewGuid().ToString(), ++order); }
        try
        {
            // Only the person's own decline here is the owner's cancellation (reason=cancelled).
            var declined = false;
            if (confirm is { } ask) { confirm = async warning => { var yes = await ask(warning); declined |= !yes; return yes; }; }
            var consent = new LocalInstall();
            var why = await RestartToUpdateCoreAsync(confirm, consent);
            var now = time.GetUtcNow();
            if (why == DeliveryHold && DeliveryRetryAt(consent.Release!, now) is { } retryAt)
            {
                using var waiting = new CancellationTokenSource();
                var delay = retryAt - now;
                var pause = Task.Delay(delay > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : delay, time, waiting.Token);
                deliveryWait = waiting;
                Changed();
                try
                {
                    await pause;
                }
                catch (OperationCanceledException) when (waiting.IsCancellationRequested) { (why, declined) = (NotNow, true); }
                finally { deliveryWait = null; Changed(); }
                if (!waiting.IsCancellationRequested)
                {
                    consent.Retrying = true;
                    var warning = WaitingOnYou;
                    var confirmed = confirm is not null && await confirm(warning ?? "The delivery wait is over. Restart to update now?");
                    consent.Accepted = confirmed && warning is not null;
                    why = confirmed ? await RestartToUpdateCoreAsync(confirm, consent) : NotNow;
                }
            }
            // Declining ends the press this restart was answering (not a newer one) as cancelled.
            if (declined && why == NotNow)
            {
                Finish(ref installRequest, consent.Request, UpdateOutcome.Refused, NotNow, code: ManageReason.Cancelled);
                log($"auto-update: manual Restart to update refused reason={ManageReason.Cancelled}: {NotNow}");
            }
            else if (why is not null)
            {
                LogManualRefusal(why);
                // Nothing else records this one: the shared status names the profile, not "ready".
                if (consent.OtherProfile) { Remember(UpdateOutcome.Refused, why, Pending, localAttempt, UpdateCode.OtherProfile); }
            }
            return why;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            log($"auto-update: manual Restart to update failed reason=exception: {e.Message}");
            throw;
        }
        finally { localAttempt = null; Volatile.Write(ref localRestart, 0); Changed(); }
    }

    internal void LogManualRefusal(string why) =>
        log($"auto-update: manual Restart to update refused reason={RefusalCode(why)}: {why}");

    static string RefusalCode(string why) => why switch
    {
        NotNow or Interrupted => InterruptionCode,
        NotInstalled or DevelopmentCopy or HostGone or SessionsUnread => ManageReason.Unavailable,
        SwitchedOff => ManageReason.Disabled,
        PolicyHold => UpdateCode.PolicyUnreadable,
        _ when why.Contains("already being installed", StringComparison.Ordinal) => ManageReason.Busy,
        _ when why.StartsWith("no update has been downloaded", StringComparison.Ordinal) => "not-downloaded",
        _ when why.StartsWith("bridge profile ", StringComparison.Ordinal) => UpdateCode.OtherProfile,
        _ when why.StartsWith("the update downloaded", StringComparison.Ordinal) => UpdateCode.ReleaseChanged,
        _ => "install-refused",
    };

    async Task<string?> RestartToUpdateCoreAsync(Func<string, Task<bool>>? confirm, LocalInstall consent)
    {
        if (updater.InstalledVersion is null) { return NotInstalled; }
        // One install at a time, this one or a device's from the tick: the loser must neither
        // clear the winner's flag nor answer its press (HostManager refuses it only once stopping).
        if (Interlocked.Exchange(ref claimed, 1) == 1) { return "an update is already being installed"; }
        var recheck = false;
        var held = false;
        try
        {
            if (installing || manager.UpdateUnderWay) { return "an update is already being installed"; }
            // A tick already under way (a check, a download) finishes first, since it may replace or
            // drop the release downloaded; none starts after it until this is done (claimed).
            await work.WaitAsync();
            held = true;
            if (installing || manager.UpdateUnderWay) { return "an update is already being installed"; }
            // The release chosen below is the one applied: a newer one found meanwhile waits until this has ended.
            using var applying = await updater.ApplyingAsync();
            SourceMoved();
            // Downloaded by Settings since the last tick: that is the one to install.
            if (updater.Ready is { } downloaded && downloaded != Pending)
            {
                Pending = downloaded;
                // The banner shows it now, whether or not this goes on to install it.
                Changed();
            }
            if (Pending is not { } to) { return "no update has been downloaded yet"; }
            if (Stale()) { return Again(to); }
            if (await OthersAsync() is { } others) { consent.OtherProfile = true; return others; }
            // Settings may have checked, or changed the feed, meanwhile: still the very release
            // read above, or nothing is stopped.
            if (Stale() || Pending != to) { return Again(to); }
            consent.Release ??= to;
            consent.Source ??= updater.Source;
            return await InstallAsync("the person chose Restart to update", confirm: confirm, consent: consent);
        }
        finally
        {
            if (held) { work.Release(); }
            Volatile.Write(ref claimed, 0);
            // Checked for and downloaded again at once, or a press that came meanwhile, now the
            // tick may run.
            if (recheck || Volatile.Read(ref again) == 1) { _ = TickAsync(); }
        }

        // The newest is downloaded at once only while downloads are automatic: otherwise nothing
        // fetches it until the person checks in Settings, so that is what they are told.
        string Again(string to)
        {
            recheck = prefs().AutoUpdate;
            return $"the update downloaded has changed since ({to} is no longer the newest for this machine): "
                + (recheck ? "the newest is being downloaded now, so try again in a moment" : "check for updates in Settings to download the newest");
        }

        // The host's own word on its process, so its pid is not counted as another profile's; a
        // host not running holds nothing to lose, and is started by the new version.
        async Task<string?> OthersAsync()
        {
            int? pid = null;
            if (host.State == LinkState.Connected)
            {
                try { pid = (await host.CallAsync<HostStatus>(HostOps.Status, timeout: TimeSpan.FromSeconds(10))).ProcessId; }
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { pid = host.Status?.ProcessId; }
            }
            if (await OthersInPackageAsync(pid) is not { } others) { return null; }
            log($"auto-update: not restarting to update: {others}");
            return others;
        }
    }

    // Only a host the package look could not place is asked over the pipes whose it is (#6497).
    async Task<string?> OthersInPackageAsync(int? pid)
    {
        // D3c (C3): a slot install stops no host, so another profile's is no reason to wait.
        if (updater.KeepsHostRunning) { return null; }
        if (await Task.Run(() => othersInPackage(pid)) is null) { return null; }
        await manager.ProveParticipantsAsync();
        return await Task.Run(() => othersInPackage(pid));
    }

    sealed class PackageReplacedException(string when = "while the host stopped") : Exception($"the package ready changed {when}")
    {
        public string When { get; } = when;
    }

    // An Update now, its download checked and its probe hold over (Going, step 3): the release it
    // goes to must be the one the person was shown (else release-changed), and nothing may keep it
    // from replacing the installation (asked before the host is asked to leave, so a departure is
    // never spent on an update that can't finish); then the host is asked to leave
    // (host.update.depart), which takes #805's lease, compares what is busy with the confirmation,
    // announces and commits. Committed, the host is stopped and the release installed, as every
    // install is. Waiting, the download is kept and the press waits for the next quiet moment.
    // Refused, it ends refused with the host's code,
    // the release still offered. A host that can't be asked, or doesn't answer, ends it refused
    // unavailable and nothing is installed: one that committed unseen is restarted by its own
    // watchdog (departure-stuck).
    async Task DepartAsync(string because, Action beforeHandoff)
    {
        // The install's mode, read once for the whole attempt (D3c): the request, the answer's reading and the apply all follow it.
        var slots = updater.KeepsHostRunning;
        UpdateNowAsk? terms;
        string? request, by;
        lock (asks) { (terms, request, by) = (installNow, installRequest, installBy); }
        if (terms is null || request is null) { return; }
        if (Pending != terms.Release)
        {
            Finish(ref installRequest, request, UpdateOutcome.Refused, $"the release ready here ({Pending}) is not the one the person was shown ({terms.Release})",
                code: UpdateCode.ReleaseChanged);
            return;
        }
        InstallationFiles.Budget fileBudget;
        try { fileBudget = await WaitForFilesAsync(); }
        catch (UpdateBlockedException e)
        {
            Finish(ref installRequest, request, UpdateOutcome.Refused, e.Message, code: ManageReason.Unavailable);
            return;
        }
        if (await VetAsync(asked: true) is ({ } why, var refusal))
        {
            Finish(ref installRequest, request, UpdateOutcome.Refused, why, code: refusal);
            return;
        }
        if (Pending != terms.Release)
        {
            Finish(ref installRequest, request, UpdateOutcome.Refused, "the release ready changed while waiting for installation files", code: UpdateCode.ReleaseChanged);
            return;
        }
        // Replaced while that was asked: the press the person made last is
        // the one carried out, by the tick queued for it. Otherwise it is departing from here on,
        // and only the host's answer, then the install, ends it.
        lock (asks)
        {
            if (installRequest != request || installNow != terms) { return; }
            if (DeferInstallForTpm(request)) { Refused(HostGone); return; }
        }
        UpdateDepartResult left;
        // D3c (#7234): a slot install asks the host for the same checks without leaving; only then is KeepRunning sent.
        try { left = await host.CallAsync<UpdateDepartResult>(HostOps.UpdateDepart, new UpdateDepartRequest(request, slots), timeout: DepartWait); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException) && !InternalCancellation(e))
        {
            Finish(ref installRequest, request, UpdateOutcome.Refused, $"the host could not be asked to leave for the update: {e.Message}", code: ManageReason.Unavailable);
            return;
        }
        // Cleared answers only KeepRunning; to a legacy request it is no answer to install on.
        if (left.Outcome == UpdateDepartOutcome.Cleared && !slots) { left = left with { Outcome = UpdateDepartOutcome.Refused, Code = ManageReason.Unavailable }; }
        switch (left.Outcome)
        {
            case UpdateDepartOutcome.Committed:
            case UpdateDepartOutcome.Cleared:
                var accept = terms.Accept;
                log($"update now: pressed on {by ?? "another device"}, going over {(accept is null ? "nothing busy" : $"{accept.Working} with a turn running and {accept.Waiting} with a question or approval waiting{(accept.Unknown == true ? ", with sessions not yet reported" : "")}")}");
                // The host left for this press: it is the one installed and answered, even should
                // another have replaced it while the host was asked.
                await InstallAsync(because, (request, true), fileBudget: fileBudget, beforeHandoff: beforeHandoff, keepHost: left.Outcome == UpdateDepartOutcome.Cleared, slotMode: slots);
                return;
            case UpdateDepartOutcome.Waiting:
                var code = UpdateProtocol.IsCode(left.Code) ? left.Code : UpdateWaitingCode.Unknown;
                lock (asks)
                {
                    if (installRequest != request) { return; }
                    (nowWaiting, quietCode, nowWaitsForQuiet) = (code, code, true);
                }
                // What the app saw idle before the host found it busy is no evidence about the
                // moment after: a quiet moment is one seen from now, and one that has already
                // begun is settled from now rather than missed until the next session change.
                idleSince = null;
                Gap();
                log($"update now: the host found the machine busier than confirmed ({code}); it installs at the next quiet moment");
                Changed();
                return;
            default:
                var refused = UpdateProtocol.IsCode(left.Code) ? left.Code! : ManageReason.Unavailable;
                Finish(ref installRequest, request, UpdateOutcome.Refused, refused == ManageReason.Expired ? Expired : $"the host did not leave for the update: {refused}", code: refused);
                return;
        }
    }

    // Nothing installed now, nothing to report: the person's decline (logged cancelled by
    // RestartToUpdateAsync alone), or a hold; never proof of the owner's cancellation by itself.
    public const string NotNow = "not now";
    public const string Interrupted = "the update was interrupted internally";
    public const string InterruptionCode = "interrupted";
    // The host's last DeliveryBusy suffix (#8864: how many sessions were still in a turn), shown with the hold's retry.
    string deliveryHoldDetail = "";
    // #9044: the sessions the host's last refusal named as in a turn, or null when it named none (unknown, not idle).
    IReadOnlyList<string>? deliveryHoldInTurn;
    public const string DeliveryHold = "a delivery or typing is still in progress on this machine";

    // "“Title”, “Other” and session 01234567 are in a turn": each by its card title, an id not listed by its start.
    // used: the UTF-8 bytes the rest of the message takes. Waiting is cut to UpdateProtocol.Reason bytes, so titles
    // shorten, then fewer are listed, until the whole message fits; null when not even one name does.
    string? InTurnNames(int used)
    {
        if (deliveryHoldInTurn is not { Count: > 0 } ids) { return null; }
        var budget = UpdateProtocol.Reason - used;
        for (var listed = Math.Min(3, ids.Count); listed >= 1; listed--)
        {
            foreach (var width in TitleWidths)
            {
                var names = ids.Take(listed).Select(id => host.Sessions.All.FirstOrDefault(s => s.Id == id) is { } s
                    ? $"\u201c{Words.Middle(!string.IsNullOrWhiteSpace(s.DisplayTitle) ? s.DisplayTitle : string.IsNullOrWhiteSpace(s.Title) ? "Untitled session" : s.Title, width)}\u201d"
                    : $"session {id[..Math.Min(8, id.Length)]}").ToList();
                if (ids.Count > listed) { names.Add($"{ids.Count - listed} more"); }
                var list = names.Count == 1 ? names[0] : $"{string.Join(", ", names[..^1])} and {names[^1]}";
                var text = $"{list} {(ids.Count == 1 ? "is" : "are")} in a turn";
                if (Bytes(text) <= budget) { return text; }
            }
        }
        return null;
    }

    static readonly int[] TitleWidths = [60, 40, 24, 12];
    static int Bytes(string s) => System.Text.Encoding.UTF8.GetByteCount(s);
    int claimed;
    int localRestart;
    // Copilot on #8730: a Restart to update's own identity, State.Request until it has a result; an automatic retry has none.
    volatile string? localAttempt;
    CancellationTokenSource? deliveryWait;
    public bool WaitingForDelivery => deliveryWait is not null;
    public void CancelDeliveryWait() => deliveryWait?.Cancel();

    sealed class LocalInstall
    {
        public string? Release { get; set; }
        public string? Source { get; set; }
        public bool Accepted { get; set; }
        public bool Retrying { get; set; }
        public string? Request { get; set; }
        // Refused before anything stopped because another profile runs from this installation.
        public bool OtherProfile { get; set; }
    }

    // Cancelled from within (ObservedUpdater.InternalCancellation): no failure counted, the press
    // kept, tried again after CheckAgainAfter.
    void RetryInterrupted(Exception error)
    {
        checkNow = true;
        interruptedRetryAt = time.GetUtcNow() + CheckAgainAfter;
        (lastCheckAt, lastCheckFailed) = (null, null);
        log($"auto-update: {Interrupted}: {error.Message} (reason={InterruptionCode})");
        Changed();
    }

    async Task<InstallationFiles.Budget> WaitForFilesAsync()
    {
        var fileBudget = new InstallationFiles.Budget(time);
        // D3c (C3): a slot install replaces no file the hosts or app run from, so none is waited for.
        if (updater.KeepsHostRunning) { return fileBudget; }
        try
        {
            await manager.WaitForInstallationFilesAsync(preflight,
                why => { fileWait = why == InstallationFiles.Unknown ? why : $"{UpdateBlockedException.Prefix}{why}; waiting for Windows to release the files"; Changed(); }, time, fileBudget);
            await manager.CheckInstallationFilesAsync(preflight, fileBudget);
            return fileBudget;
        }
        finally { fileWait = null; Changed(); }
    }

    sealed class InstallRefusedException(string reason, string? code = null, bool hold = false) : Exception(reason)
    {
        public string? Code { get; } = code;
        public bool Hold { get; } = hold;
    }

    // Whether the host answers its pipe, for the stop's ACK gate; a probe that can't tell counts as running.
    async Task<bool> HostAnswersAsync()
    {
        try { using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10), time); return await manager.IsRunningAsync(bound.Token); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return true; }
    }

    // Null once the release has been applied (which, for real, ends this process); otherwise why
    // not, still on this version with the host back. answers: the press this install answers, as
    // the tick decided it, and whether the host departed for it (an Update now), which it then
    // answers whatever press has come since; else the one being carried out now.
    async Task<string?> InstallAsync(string because, (string? Request, bool Departed)? answers = null, Func<string, Task<bool>>? confirm = null, InstallationFiles.Budget? fileBudget = null, Action? beforeHandoff = null, LocalInstall? consent = null, bool? keepHost = null, bool? slotMode = null)
    {
        var started = time.GetTimestamp();
        var handedOff = false;
        var to = consent?.Release ?? Pending!;
        var source = consent?.Source ?? updater.Source;
        var sourceKey = updater.SourceKey;
        var request = answers is { } pinned ? pinned.Request : Asked(UpdateAskKind.Install);
        var departed = answers is { Departed: true } ? request : null;
        // D3c: the hosts stay for a slot install, automatic or Cleared (#7234); a departure the host committed is stopped as
        // ever, even by the slot updater (an older host that ignored KeepRunning), so it is never left fenced.
        // The install's mode (slots or legacy), pinned for the apply; and whether the host stays, which a departure the host
        // committed (an older host) overrides even in slot mode.
        var mode = slotMode ?? updater.KeepsHostRunning;
        var keep = keepHost ?? (departed is null && mode);
        var local = answers is null;
        var asked = !local && request is not null;
        if (consent is not null) { consent.Request ??= request; }
        var accepted = consent?.Accepted == true;
        bool open;
        try { open = WindowOpen(); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { open = false; }
        // The host comes back from a failed install, or from the app quitting mid-way (HostManager).
        try
        {
            if (updater.Ready != to || updater.Source != source) { throw new PackageReplacedException(consent?.Retrying == true ? "while waiting for delivery" : "before the install"); }
            if (departed is null)
            {
                fileBudget ??= await WaitForFilesAsync();
                var nonFileWork = time.GetTimestamp();
                // Manual recovery may have no app link; HostManager still holds any live host it finds.
                if ((!local || host.State == LinkState.Connected) && await ProbeBusyAsync() is { } probe) { lastProbe = probe; Changed(); return local ? probe : NotNow; }
                lastProbe = null;
                var vetted = await VetAsync(asked, local);
                if (vetted.Why is { } why) { throw new InstallRefusedException(why, vetted.Code); }
                if (local && !accepted && WaitingOnYou is { } warning)
                {
                    if (consent?.Retrying == true || confirm is null) { return warning; }
                    if (!await confirm(warning)) { return NotNow; }
                    accepted = true;
                    if (consent is not null) { consent.Accepted = true; }
                    vetted = await VetAsync(local: true);
                    if (vetted.Why is { } since) { throw new InstallRefusedException(since, vetted.Code); }
                }
                fileBudget.ExcludeSince(nonFileWork);
                if (!keep) { await manager.CheckInstallationFilesAsync(preflight, fileBudget, fresh: true); }
            }
            else if (!keep) { await manager.CheckInstallationFilesAsync(preflight, fileBudget ??= new InstallationFiles.Budget(time), fresh: true); }
            Validate();
            updatingIn = open ? to : null;
            installingAt = null;
            installing = true;
            Changed();
            // A stop that answers a device's press (its own, or a local restart over one waiting) waits until the host has
            // ACKed that it's under way; otherwise the host and devices would still show the older request (#8730 Q35, Q34).
            // A local restart with the host itself down (its pipe unanswered, not just the app's link: StopHostAsync stops
            // any host that answers, Q34 on b7586008) is recovery: no host to mislead, and the press is kept for it.
            var gated = request is not null && (asked || host.State == LinkState.Connected || await HostAnswersAsync());
            if (Reporting is { } report && !await report() && gated) { throw new InstallRefusedException(PressUnreported); }
            // At the stop too, from the very host that answers it (by the link's instance key): an earlier host's ACK is in its memory alone (Q34 on 7b1e3120), and the link may still hold one gone (QL on d2e9f963).
            Func<string, Task>? atStop = request is null || Reporting is not { } again ? null : async answering =>
                { var link = host.HostInstance; if (!await again() || link != answering || host.HostInstance != answering) { throw new InstallRefusedException(PressUnreported); } };
            log($"auto-update: installing {to}, as {because}");
            deliveryHeldStreak = deliveryHeldLast;
            deliveryHeldLast = false;
            // CLI clients (a send, an inbox read) get a moment to finish before the package is ended under them.
            if (ClientsEnded is { } clients) { await clients(ClientsWait); }
            var abandonProbes = manager.InstallationOwnsProbes();
            if (abandonProbes) { log("auto-update: detaching verified usage probe waits for the install"); }
            // The same budget, so the entry check reuses the clear scan just made; the last scan
            // runs after the stop's waits, right before the handoff (#2884 review).
            await manager.StopAndApplyAsync(() =>
            {
                Validate();
                Record(prefs, save, updater, request, open);
                installingAt = time.GetUtcNow();
                Changed();
            }, () =>
            {
                // Settings' checks and downloads do not wait for this one: one may have replaced the
                // package while the host stopped, and Velopack applies whatever is ready. Only the
                // release chosen, from the source it was chosen on, is applied (Copilot, r4487830884).
                if (updater.Ready != to || updater.Source != source) { throw new PackageReplacedException(); }
                // A successful real handoff ends this process, without the tick's finally.
                beforeHandoff?.Invoke();
                save(prefs() with { UpdateDeliveryRetry = null });
                // Ok is handed to the installer: a real handoff ends this process, so nothing after it is recorded.
                Journalled(UpdateStepCode.Install, started, to);
                handedOff = true;
                JournalWrites.Wait(JournalFlushAtMost);
                updater.ApplyAndRestart(to, HandedOver(prefs, save), mode);
            }, preflight, waitForFiles: false, fileBudget: fileBudget, abandonUsageProbes: abandonProbes, keepsHostRunning: keep,
                // A person's press lets headless turns finish rather than refusing at once (#8864); not once the host has
                // committed an Update now's departure, which closed delivery, so no turn needing one could finish and the
                // wait would only outlast the departure watchdog (#8945 a). An unattended install holds each session as
                // it goes idle too, for a shorter wait: with none, a busy fleet is never idle at one instant (#2866).
                turnWait: departed is not null ? null
                    : local || asked ? HostStopRequest.PersonTurnWait : HostStopRequest.AutoTurnWait,
                // Only a person's press goes on past it (Q2, #9043): an unattended one refuses, ending no session mid-turn.
                overTurns: departed is null && (local || asked), beforeStop: atStop);
            return null;
        }
        // Replaced while the host stopped: nothing failed, and the host is back (HostManager). What
        // is ready now is offered instead, with its own notes when it is installed.
        catch (PackageReplacedException e)
        {
            Journalled(UpdateStepCode.Install, started, to, JournalOutcome.Refused);
            // A departed press ends below; its journal goes in this same save, so a restart before End cannot replay it (D2).
            var replaced = prefs();
            save(replaced with { UpdatedFrom = null, UpdateNotes = null, UpdateRequest = null, UpdateWindowOpen = false, UpdateHandedOver = false,
                UpdateInstallPress = departed is not null && replaced.UpdateInstallPress?.Request == departed ? null : replaced.UpdateInstallPress });
            installing = false;
            Pending = null;
            checkedAt = null;
            if (seenSource == updater.Source && updater.Ready is { } now) { Downloaded(now); }
            log($"auto-update: not installing {to}: the package ready changed {e.When}; {(Pending is { } next ? $"{next} is offered instead" : "checking again")}");
            // The host left for an Update now's press, which can't leave again: it ends here.
            if (departed is not null) { End(UpdateOutcome.Refused, $"the release ready changed {e.When}", UpdateCode.ReleaseChanged); }
            Changed();
            return $"the update downloaded changed {e.When} ({to} is no longer the one ready): "
                + (Pending is { } offered ? $"{offered} is ready now, so choose Restart to update again" : "it is being checked for again");
        }
        // Another install got there first (Settings' Restart to update, or this one's other path):
        // that one is installing, and recorded it.
        catch (UpdateUnderWayException e)
        {
            const string already = "an update is already being installed on this machine";
            log($"auto-update: not installing {to}: {e.Message}");
            installing = false;
            End(UpdateOutcome.Refused, already, ManageReason.Busy);
            Changed();
            return already;
        }
        catch (StatusReadDeferredException) { Changed(); return NotNow; }
        // U9 (#6842): the volume lacks room for the slot, or its free space couldn't be read; nothing is left staged. Deferred,
        // not failed: the package kept, no failure's backoff, but an automatic try waits for the low-disk one (LowDiskLately).
        catch (LowDiskException e)
        {
            if (handedOff) { Journalled(UpdateStepCode.Install, started, to, JournalOutcome.Refused); }
            installing = false;
            DeferredForLowDisk(to);
            var low = prefs();
            save(low with { UpdatedFrom = null, UpdateNotes = null, UpdateRequest = null, UpdateWindowOpen = false, UpdateHandedOver = false,
                UpdateInstallPress = request is not null && low.UpdateInstallPress?.Request == request ? null : low.UpdateInstallPress });
            log($"auto-update: deferring {to} reason={e.Code}: {e.Message}");
            if (request is null) { Remember(UpdateOutcome.Refused, e.Message, to, null, e.Code); }
            else { End(UpdateOutcome.Refused, e.Message, e.Code); }
            HoldOver(); Changed(); return e.Message;
        }
        catch (InstallRefusedException e)
        {
            installing = false;
            // Refused at the stop (Q34), after begin recorded the install: undone, as the other catches after it do.
            if (installingAt is not null) { save(prefs() with { UpdatedFrom = null, UpdateNotes = null, UpdateRequest = null, UpdateWindowOpen = false, UpdateHandedOver = false }); }
            if (e.Hold)
            {
                log($"auto-update: deferring {to} reason=not-quiet: the install conditions changed before handoff");
                HoldOver(); Changed(); return NotNow;
            }
            Journalled(UpdateStepCode.Install, started, to, JournalOutcome.Refused);
            // Another profile that started after the precheck: the shared status names it, not "ready" (#8730).
            // A local restart logs its own refusal (LogManualRefusal); an automatic one is logged here.
            if (request is null && e.Code == UpdateCode.OtherProfile)
            {
                if (!local) { log($"auto-update: refused reason={e.Code}: {e.Message}"); }
                Remember(UpdateOutcome.Refused, e.Message, to, local ? localAttempt : null, e.Code);
            }
            else if (request is null) { Refused(e.Message); }
            else { End(UpdateOutcome.Refused, e.Message, e.Code); }
            HoldOver(); Changed(); return e.Message;
        }
        // #6493: the host would not stop while a delivery or typing outlasted its fence, and is still
        // running. Nothing failed and nothing typing is cut: an install going ahead by itself keeps
        // its press. Back off 1/2/4/5 minutes without recording a failed update. A local install
        // keeps its package and consent while waiting; an already departed Update now cannot retry.
        // A person's press refused past its turn wait (#8864) carries how many sessions were still in a turn; it is shown with the hold.
        catch (HostRefusedException e) when (departed is null && e.Message.StartsWith(HostStopRequest.DeliveryBusy, StringComparison.Ordinal))
        {
            deliveryHoldDetail = e.Message[HostStopRequest.DeliveryBusy.Length..];
            deliveryHoldInTurn = e.InTurn;
            var hold = DeliveryHold + deliveryHoldDetail;
            var p = prefs();
            var previous = p.UpdateDeliveryRetry;
            var attempts = previous?.Release == to && previous.Source == sourceKey ? Math.Clamp(previous.Attempts, 0, 3) + 1 : 1;
            var retryAt = time.GetUtcNow().AddMinutes(Math.Min(1 << (attempts - 1), 5));
            save(p with
            {
                UpdatedFrom = null,
                UpdateNotes = null,
                UpdateRequest = null,
                UpdateWindowOpen = false,
                UpdateHandedOver = false,
                UpdateDeliveryRetry = new(to, sourceKey, attempts, retryAt),
            });
            installing = false;
            lastProbe = DeliveryHold;
            if (!deliveryHeldStreak || deliveryHeldFor != to)
            {
                deliveryHeldFor = to;
                deliveryHeldSince = time.GetUtcNow();
                deliveryHeldCount = 0;
            }
            deliveryHeldCount++;
            deliveryHeldLast = true;
            // #9035: each later hold is logged too, so a stall that never reaches Update.exe is visible.
            if (deliveryHoldLoggedFor != to)
            {
                log($"auto-update: waiting to install {to}: {hold}");
                deliveryHoldLoggedFor = to;
            }
            else
            {
                log($"auto-update: still waiting to install {to} (held {deliveryHeldCount} times since {deliveryHeldSince.ToLocalTime():t}): {hold}; retrying at {retryAt.ToLocalTime():t}");
            }
            HoldOver(); Changed(); return local ? DeliveryHold : NotNow;
        }
        // HostManager's first read of its own host ran out before anything was held, stopped or
        // sent: an accepted press not yet departed waits for the host, as in VetAsync, and is
        // vetted afresh. Any later failure, or a departed Update now, ends it below.
        catch (HostBusyException e) when (e.StatusUnreadable && departed is null && asked && RetainsAccepted(request))
        {
            save(prefs() with { UpdatedFrom = null, UpdateNotes = null, UpdateRequest = null, UpdateWindowOpen = false, UpdateHandedOver = false });
            installing = false;
            var why = $"the host's status could not be read before the install: {e.Message}";
            if (why != acceptedHostFailure) { log($"update: accepted press retained for host recovery: {why}"); }
            acceptedHostFailure = why;
            Changed();
            return NotNow;
        }
        // Cancelled from within before hand-over: nothing failed. The press is kept, its journal with
        // it (D2); a departed Update now departs again once quiet, the host deciding (GoAhead).
        catch (Exception e) when (InternalCancellation(e) && !prefs().UpdateHandedOver)
        {
            // The Ok already journalled for a handoff that was then interrupted.
            if (handedOff) { Journalled(UpdateStepCode.Install, started, to, JournalOutcome.Cancelled); }
            installing = false;
            lock (asks) { if (departed is not null && !keep && installRequest == departed) { (interruptedDeparture, idleSince) = (departed, null); } }
            // A Cleared press is spent on the host with nothing departed to go on again: it ends here, interrupted.
            if (departed is not null && keep) { End(UpdateOutcome.Refused, Interrupted, InterruptionCode); }
            save(prefs() with { UpdatedFrom = null, UpdateNotes = null, UpdateRequest = null, UpdateWindowOpen = false, UpdateHandedOver = false });
            RetryInterrupted(e);
            return Interrupted;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            // Still this version: nothing to announce. Still offered while the updater has it
            // downloaded, for the person to try again when they choose; never tried again by itself.
            Journalled(UpdateStepCode.Install, started, to, failure: e);
            var step = prefs().UpdateHandedOver ? "restarting" : "installing";
            // The failed press's journal goes in this same save: a restart before End must not replay it (D2).
            var failed = prefs();
            save(failed with { UpdatedFrom = null, UpdateNotes = null, UpdateRequest = null, UpdateWindowOpen = false, UpdateHandedOver = false,
                UpdateInstallPress = request is not null && failed.UpdateInstallPress?.Request == request ? null : failed.UpdateInstallPress });
            if (updater.Ready != to) { Pending = null; }
            checkedAt = time.GetUtcNow();
            save(UpdateBackoff.Failed(prefs(), checkedAt.Value, to, out var retryAt));
            log($"auto-update: installing {to} failed: {e.Message}; update failed, retrying at {retryAt.ToLocalTime():t}");
            installing = false;
            Changed();
            // Kept for the devices whether a device asked for it or the person here did: the old
            // release still runs, and no later start would say so.
            if (request is null) { Remember(UpdateOutcome.Failed, e.Message, to, null, step: step); }
            else { End(UpdateOutcome.Failed, e.Message, step: step); }
            return $"installing {to} failed: {e.Message}";
        }

        void Validate()
        {
            if (updater.Ready != to || updater.Source != source || Stale()) { throw new PackageReplacedException("while preparing the install"); }
            if (departed is not null) { return; }
            if (!local && (Asked(UpdateAskKind.Install) != request || NowPress)) { throw new InstallRefusedException(NotNow); }
            if (asked && DeferInstallForReconnect(request)) { throw new InstallRefusedException(NotNow, hold: true); }
            if (!updater.KeepsHostRunning && othersInPackage(host.Status?.ProcessId) is { } other) { throw new InstallRefusedException(other, UpdateCode.OtherProfile); }
            if (WhyNot(asked || local) is { } why && !(local && why == HostGone))
            {
                if (asked && why == HostGone && DeferInstallForTpm())
                {
                    Refused(why);
                    throw new InstallRefusedException(NotNow, hold: true);
                }
                throw new InstallRefusedException(why, ManageReason.Unavailable);
            }
            if (asked && host.Status?.ReadOnly is { } readOnly) { throw new InstallRefusedException($"this machine is read-only for other devices now: {readOnly}", ManageReason.ReadOnly); }
            if (manager.UpdateUnderWay) { throw new UpdateUnderWayException(); }
            if (lastProbe is not null || (!local && GoAhead(asked, time.GetUtcNow(), admitted: true) is null)) { throw new InstallRefusedException(NotNow, hold: true); }
            // #6481 (51 seen): a turn, question or session that came or went after the person chose
            // Restart to update no longer undoes that install attempt.
            // With no dialog shown (all idle), a session that became busy was never accepted.
            if (local && !accepted && WaitingOnYou is not null) { throw new InstallRefusedException("a session became busy before the update started; choose Restart to update again"); }
            if (updater.Ready != to || updater.Source != source || Stale()) { throw new PackageReplacedException("while validating the install"); }
        }

        // How the press this answered ended: the one being carried out, or the Update now the host
        // left for, kept for its device even should a newer press have replaced it since.
        void End(UpdateOutcome outcome, string reason, string? code = null, string? step = null)
        {
            if (departed is not null && Asked(UpdateAskKind.Install) != departed)
            {
                log($"update: asked {outcome.ToString().ToLowerInvariant()}: {reason} ({code ?? "no code"})");
                Remember(outcome, reason, to, departed, code, step);
                return;
            }
            Finish(ref installRequest, request, outcome, reason, to, code, step);
        }
    }

    // Before an update is applied, by the app or from Settings: what the new version's first start
    // announces, and the press from another device it answers, if one asked for it. From Settings,
    // that is the Install a device pressed and the app has not yet carried out: Settings installs
    // the release it would have.
    public static void Record(Func<AppPreferences> prefs, Action<AppPreferences> save, IUpdater updater, string? request = null, bool windowOpen = false) =>
        save(UpdateBackoff.Attempting(prefs(), updater.Ready) with
        {
            UpdatedFrom = updater.InstalledVersion,
            UpdateNotes = updater.PendingNotes,
            UpdateRequest = request ?? prefs().UpdateInstallAsked,
            UpdateWindowOpen = windowOpen,
            UpdateHandedOver = false,
            UpdateReturned = null,
        });

    // Once Update.exe has started (IUpdater.ApplyAndRestart's handedOver): an install was attempted,
    // so a next start still on this version says it couldn't install (#1167).
    public static Action HandedOver(Func<AppPreferences> prefs, Action<AppPreferences> save) =>
        () => save(prefs() with { UpdateHandedOver = true });

    // Settings' Update and restart failed, the old release still running: kept for the devices as
    // an automatic install that fails is. The press a device made, if Settings took it on, is left
    // to the app, which still carries it out. recorded: Settings had recorded the install (Record),
    // whose markers go with it; a download that failed before then leaves them alone, since they
    // may be an automatic install's, under way meanwhile.
    public static void Failed(Func<AppPreferences> prefs, Action<AppPreferences> save, IUpdater updater, string? to, string reason, bool recorded = true,
        TimeProvider? time = null)
    {
        var step = !recorded ? "downloading" : prefs().UpdateHandedOver ? "restarting" : "installing";
        var result = new UpdateResult { Outcome = UpdateOutcome.Failed, From = updater.InstalledVersion, To = to, Reason = reason, Step = step, At = (time ?? TimeProvider.System).GetUtcNow() };
        save(recorded ? prefs() with { UpdatedFrom = null, UpdateNotes = null, UpdateRequest = null, UpdateWindowOpen = false, UpdateHandedOver = false, LastUpdate = result } : prefs() with { LastUpdate = result });
        (updater as ObservedUpdater)?.Noted();
    }

    // The first start after an update: what it came to, once, and how it went kept for the
    // account's other devices (State.Last), the press it answers with it. Where the window was open
    // when the update was handed over, the app opens it again and says it there (the Updated bar,
    // or why it couldn't install, with Try again); otherwise a toast does (#1167). A failed install
    // is never silent: Update.exe, silent, says nothing itself, and restarts this old version.
    public static UpdateAnnouncement? Announce(Func<AppPreferences> prefs, Action<AppPreferences> save, IUpdater updater, IToastSink sink, Action<string> log,
        TimeProvider? time = null, Func<CancellationToken, string?>? blockers = null)
    {
        if (prefs().UpdatedFrom is not { } from) { return null; }
        var notes = prefs().UpdateNotes;
        var open = prefs().UpdateWindowOpen;
        var attempted = prefs().UpdateFailedRelease;
        var handedOver = prefs().UpdateHandedOver;
        var now = updater.InstalledVersion;
        var took = now is not null && now != from;
        var at = (time ?? TimeProvider.System).GetUtcNow();
        // Still this version, and Update.exe never started (the app quit or ended between recording
        // the install and handing it over): no install was attempted, so there is nothing to tell
        // the person (Creative on #1181), only the log and the devices.
        var aborted = !took && !handedOver;
        save(prefs() with
        {
            UpdatedFrom = null,
            UpdateNotes = null,
            UpdateRequest = null,
            UpdateWindowOpen = false,
            UpdateHandedOver = false,
            UpdateInProgress = null,
            UpdateReturned = took && handedOver && now is { } target && target == attempted
                ? UpdateProtocol.Fit(new UpdateState { Back = new UpdateBack(from, target, prefs().UpdateRequest, at) }).Back : null,
            LastUpdate = new UpdateResult
            {
                Outcome = took ? UpdateOutcome.Updated : UpdateOutcome.Failed,
                From = from,
                To = now,
                Reason = took ? null : aborted ? "the update was not handed to the installer: the app ended first" : $"the update did not take: still {now ?? "not installed"}",
                Request = prefs().UpdateRequest,
                Step = took ? null : handedOver ? "restarting" : "installing",
                At = at,
            },
        });
        if (aborted)
        {
            log($"the update from {from}{(attempted is null ? "" : $" to {attempted}")} was not handed to the installer: the app ended first; nothing was installed");
            return null;
        }
        if (!took)
        {
            // Update.exe failed after this app's earlier run ended (error 5 moving a held file, say)
            // and started this one: the failure and its next try are kept (UpdateBackoff), and what
            // holds the files is named, best effort.
            save(UpdateBackoff.Failed(prefs(), at, prefs().UpdateFailedRelease, out var retryAt));
            string? held = null;
            // Bounded like the update's own wait (#2858): a stuck scan must not hold up startup.
            try { held = new InstallationFiles.Budget(time ?? TimeProvider.System).ProbeOnceAsync(blockers, default).GetAwaiter().GetResult(); }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { }
            log($"the update from {from} did not take: still {now ?? "not installed"}{(held is null ? "" : $"; {UpdateBlockedException.Prefix}{held}")}; update failed, retrying at {retryAt.ToLocalTime():t}");
            var failed = new UpdateAnnouncement(false, from, now ?? from, attempted, open);
            if (!open && prefs().Toasts) { sink.Show(new ToastNotice("agent-bridge-updated", ToastXml.CouldNotInstall(failed.Message), Quiet: true)); }
            return failed;
        }
        save(UpdateBackoff.Cleared(prefs()));
        log($"updated from {from} to {now}");
        if (!open && prefs().Toasts) { sink.Show(new ToastNotice("agent-bridge-updated", ToastXml.Updated(now!, from, notes), Quiet: true)); }
        return new UpdateAnnouncement(true, from, now!, attempted, open);
    }
}

// What the first start after an update came to (AutoUpdater.Announce). Took: the version changed.
// Now: the version running; Attempted: the one being installed, when known. WindowOpen: the
// window was open when the update was handed over, so the app opens it again and says it there.
public sealed record UpdateAnnouncement(bool Took, string From, string Now, string? Attempted, bool WindowOpen)
{
    // The failure in the person's words (#1167), from versions alone: never an error's own text.
    public string Message => Took
        ? $"Updated to version {Now}."
        : Attempted is { } v && v != Now
            ? $"Couldn't install version {v}. {Product.Name} is still on {Now}."
            : $"Couldn't install the update. {Product.Name} is still on {Now}.";
}
