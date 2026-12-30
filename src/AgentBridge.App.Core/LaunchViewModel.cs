using System.Text;
using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// One entry of a picker: what is sent, and what the person reads, with why a machine cannot launch
// now (ui.md §6.15 rule 2). A Disabled one is listed but cannot be picked.
public sealed record Choice(string Value, string Label, string? Why = null, bool Disabled = false)
{
    public override string ToString() => Label;
}

// The Launch page (pwa/js/ui/launch-view.js, which follows agent-ha-bridge's launch card):
// starting or resuming a session on any of the account's machines that can (sessions.launch).
// What it offers comes from that machine (launch.options), never from here: an agent,
// workspace or model the machine does not list cannot be picked. The machine's Deliveries send
// each press, and resend it with the same request until there is an outcome; once a session
// has started the window goes to its card. The prompt goes whole, up to 16 KiB.
//
// Where the machine takes sessions from the account's other machines (sessions.transfer), Resume
// also lists the sessions they offer (sessions.transfer.serve), by machine. Picking one brings
// its transcript over as a new session, in the workspace picked, with a command this app signs as
// a person's device for the machine it is on (Transfers, v1-transfer.md); the original stays. A
// transfer to this machine goes to its host through the relay, never the pipe (Fleet.Loopback).
//
// A launched agent asking whether to trust its folder is shown here too, and answered from here
// where the machine allows it (LaunchViewModel.Trust.cs). A machine that does not take launches
// now is still listed with why (LaunchViewModel.Machines.cs); a View only one can be picked, and one
// picked as it stopped stays picked, to show such a question read-only.
public sealed partial class LaunchViewModel : Observable
{
    const string ApproveHint = "use Approve a folder";
    // ui.md 6.15 rule 7: this machine's folders are approved here, through Settings; another's only at it. Nothing is approved remotely.
    bool OnWindows => machine?.Host.Hello?.Machine.Os == "windows";
    public bool ApprovesHere => machine?.IsLocal == true && OnWindows;
    string WorkspaceApprovalHint => ApprovesHere ? ApproveHint
        : OnWindows ? $"approve a folder at {Name}, in the {Product.Name} app's Settings" : $"at {Name}, run: agent-bridge-host workspace add <folder>";
    public bool ShowApproveFolder { get; private set; }
    public event Action? ApproveFolderRequested;
    // Rechecked at the press: Settings > Add folder edits this machine's list, never another's.
    public void ApproveFolder() { if (ShowApproveFolder && ApprovesHere && !InspectOnly) { ApproveFolderRequested?.Invoke(); } }
    public const string ResumeIncompleteNotice = "Some sessions weren't checked in time. Reload choices to try again.";
    const string Key = "launch";
    const string AgentDefault = "";
    // A launch waits for its session to register (60 s on the host) and, for Copilot, for its
    // window to be ready, as the PWA's launch does.
    static readonly TimeSpan LaunchTimeout = TimeSpan.FromSeconds(120);
    // launch.options can take a minute on a slow machine: Agency's profiles are two commands of up
    // to 20 s each, and listing resumable sessions another 20 s.
    static readonly TimeSpan OptionsTimeout = TimeSpan.FromSeconds(90);
    // How long a machine has to answer for the sessions it hands on when what its link holds is not fresh: past it, it counts as
    // one that did not answer (SourcesIncompleteText), on the page's clock (MainViewModel.Time; Eng R7b, #7708).
    public static readonly TimeSpan SourcesDeadline = TimeSpan.FromSeconds(15);

    readonly MainViewModel main;
    readonly IUiDispatcher ui;
    Machine? machine;
    LaunchOptions? options;
    string? error;
    int loads;
    // The load the other machines' sessions were last asked for: a refresh of the shown machine's own choices alone leaves it.
    int sourcesLoad;
    bool loading;
    bool filling;
    string scope = "";
    bool permissionsSet;
    string? handled;
    // Every machine's launches are followed, not only the one on screen: one pressed before
    // switching machines still opens its session when it starts.
    readonly Dictionary<Machine, Action<Delivery>> watching = [];
    readonly Dictionary<Machine, Action> noticing = [];
    // The last launch pressed here, whichever machine it went to: its progress and outcome stay on
    // the page until the next press, whatever is picked since. One is on its way at a time. lost:
    // its machine left before saying what became of it.
    Machine? lastMachine;
    string lastName = "";
    string? lastAgent;
    Delivery? last;
    string? lost;
    // The machine last picked by hand, picked again when it comes back after dropping out.
    string? wanted;
    // What was picked on each machine, by its key: a machine that drops out for a moment, or is
    // left for another and picked again, comes back with the choices still offered as they were.
    readonly Dictionary<string, Picks> picked = new(StringComparer.Ordinal);
    // Whether the page is on screen: its choices are fetched only then.
    bool shown;
    // With what is still being checked and the notes shown (LaunchViewModel.Memory), so coming back changes neither.
    sealed record Picks(Choice? Resume, Choice? Agent, Choice? Workspace, Choice? Model, Choice? Effort, Choice? Context, Choice? Permissions, bool PermissionsSet, string Scope,
        Dictionary<string, Choice> Seeded, Dictionary<string, string> Gone, bool ResumeGone);
    string prompt = "";
    string coordinatorRole = "";
    string fleetName = "";
    bool mayStartAgents = true;
    bool mayStartAgentsEdited;
    // Ticked by default (owner decision, Dec 15: headless by default).
    bool headless = true;
    // What stops the form being launched now (no prompt for Codex, too long...): about the form,
    // not the last launch, so it is said apart from that launch's outcome and its Try again.
    string problem = "";
    // What the account's other machines offer to bring here, for the machine shown; and whether
    // they have been asked yet, since a session picked from one before is kept until they answer.
    IReadOnlyList<TransferSource> sources = [];
    bool sourcesKnown;
    // The machines not heard from in the last answer, by host id (a session picked on one stays picked), named on
    // the page. Turned over by each notice from another machine's catalog, which asks again.
    IReadOnlyList<(string HostId, string Name)> sourcesMissing = [];
    // Those whose link was still coming up when asked (TransferSources.Pending): not said, and a session picked on one stays picked.
    IReadOnlyList<(string HostId, string Name)> sourcesPending = [];
    // The machines that did not answer when last asked (missing, pending or away): a session picked from one stays picked.
    HashSet<string> unanswered = [];
    int sourceNotices;
    // Discovery's bookkeeping: each run is numbered and only the latest one's answer is taken (an
    // answer from before an account switch never is); what it asked with (SourcesKey); and whether
    // one is on its way, so a change meanwhile asks again once it is back rather than twice at once.
    int sourcesRun;
    string? sourcesAsked;
    bool sourcesBusy;
    // Where the last launch went: its machine's Deliveries, or for a transfer to this machine, the
    // loopback's; and for a transfer, what it was brought from, to sign again for a new request.
    Machine? lastVia;
    TransferSource? lastSource;
    Machine? watchedLoopback;
    Fleet? watchedFleet;

    public LaunchViewModel(MainViewModel main, IUiDispatcher ui)
    {
        this.main = main;
        this.ui = ui;
        main.MachinesUpdated += MachinesUpdated;
        main.RosterRead += () => ui.Post(() => { TakenFleetNames(); Raise(nameof(FleetNameError)); });
        main.OfflineMachines.CollectionChanged += (_, _) => MachinesUpdated();
        MachinesUpdated();
        WatchSummary();
    }

    // The loopback's launches are followed as this machine's, and what it offers redraws the page.
    void WatchLoopback()
    {
        if (main.Fleet is { } f && f != watchedFleet)
        {
            watchedFleet = f;
            f.LoopbackChanged += () => ui.Post(() => { WatchLoopback(); if (machine?.IsLocal == true) { Draw(); } Rediscover(); RelistLocalTrust(); });
            f.AccountChanged += () => ui.Post(OnAccountChanged);
            // The relay back for the same account changes no machine and, with no loopback made yet,
            // no loopback either: only the link's own state says discovery can now be answered.
            f.Changed += () => ui.Post(() => { Rediscover(); RelistLocalTrust(); });
            f.PresenceChanged += () => ui.Post(Rediscover);
        }
        var now = main.Fleet?.CurrentLoopback;
        if (now == watchedLoopback) { return; }
        if (watchedLoopback is { } before) { before.Host.LaunchOptionsCache.Changed -= OnLoopbackNotice; }
        if (now is not null) { now.Host.LaunchOptionsCache.Changed += OnLoopbackNotice; }
        if (watchedLoopback is { } was)
        {
            // Dropped (another account): the local machine stays in AllMachines, so its leaving is
            // never seen there, and a launch through it would wait for ever with Launch disabled.
            // One whose outcome is in is shown as it ended; one still on its way is unconfirmed.
            if (lastVia == was && lost is null && last is not null && main.MachineOf(Machine.LocalKey) is { } local)
            {
                if (was.Deliveries.Get(Key) is { State: DeliveryState.Done or DeliveryState.Failed } final && final.Request == last.Request) { OnDelivery(local, final, was); }
                else if (Pending)
                {
                    lost = "Not confirmed: the relay connection to this machine's bridge changed before it said whether the launch started. Check at this machine before launching again.";
                    Show();
                }
            }
            was.Deliveries.Changed -= OnLoopback;
        }
        watchedLoopback = now;
        if (now is not null) { now.Deliveries.Changed += OnLoopback; }
        // Try again goes only through the loopback in use (ShowResend).
        Show();
    }

    void OnLoopback(Delivery d)
    {
        if (main.MachineOf(Machine.LocalKey) is { } local) { OnDelivery(local, d, watchedLoopback); }
    }

    // Another account: its machines are not the last one's, so nothing learnt from those (their
    // names, their sessions) is offered or kept picked, and an answer still on its way is dropped.
    void OnAccountChanged()
    {
        sources = [];
        sourcesKnown = false;
        sourcesMissing = sourcesPending = [];
        unanswered = [];
        sourcesRun++;
        sourcesBusy = false;
        sourcesAsked = null;
        if (resume is { Value: ['@', ..] }) { resume = null; }
        foreach (var (key, p) in picked.ToList())
        {
            if (p.Resume is { Value: ['@', ..] }) { picked[key] = p with { Resume = null }; }
        }
        Draw();
        Rediscover();
    }

    // What discovery depends on: the account and the relay's state, the machine's own link (for this
    // one, its loopback's), whether it takes sessions from others now, the hosts online, this
    // machine's among them (a source for any other), each other machine's link, whether each says
    // it serves transfers (a hello can change that on a link that stays up) and their notices.
    string SourcesKey(Machine m) => $"{SourcesDeps(m)}|{sourceNotices}";
    // The same but the notices, which only ever ask for another read: an answer is taken across them, or frequent ones starve it.
    string SourcesDeps(Machine m) =>
        $"{main.Fleet?.Account}|{main.Fleet?.State}|{(m.IsLocal ? watchedLoopback : m)?.Host.State}|{TakesTransfers(m)}|{main.Fleet?.Presence}" +
        $"|{string.Join(',', main.AllMachines.Where(o => !o.IsLocal).Select(o => $"{o.Key}:{o.Host.State}:{o.Offline}:{o.Host.Can(TransferProtocol.ServeCapability)}"))}|{string.Join(',', RosterOnly().Select(o => o.HostId))}" +
        $"|{watchedLoopback?.Host.State}:{watchedLoopback?.Host.Can(TransferProtocol.ServeCapability)}";

    // Another machine's catalog changed (a session ended there), or its events gapped: what it hands on is read again.
    void OnSourceNotice() => ui.Post(() => { sourceNotices++; Rediscover(); });

    // Copilot review (#10378): with this machine shown, its loopback's notice is its own reload (OnOptionsChanged), not a reason to read the others again.
    void OnLoopbackNotice() => ui.Post(() => { if (machine?.IsLocal != true) { sourceNotices++; Rediscover(); } });

    // The machines a session may be brought to m from (#7708): every other machine of the account, and this one, through its loopback
    // (as a transfer to this one goes), when m is another. One offline, or this one unlisted by the relay, goes in away: named, never unsaid.
    // The relay's offline roster's machines with no connection kept (offline since before the app started, or gone Fleet.OfflineKeep):
    // they cannot answer either, so they are named too, never left out quietly (Copilot review, #8837).
    IEnumerable<(string HostId, string Name)> RosterOnly() =>
        main.OfflineMachines.Where(o => o.Id != main.LocalMachineId && main.AllMachines.All(m => m.Key != o.Id)).Select(o => (o.Id, o.Name));

    List<(string HostId, Machine Machine)> SourcesFor(Fleet f, Machine m, List<(string HostId, string Name)> away)
    {
        List<(string, Machine)> list = [];
        foreach (var o in main.AllMachines.Where(o => !o.IsLocal && o != m)) { if (o.Offline) { away.Add((o.Key, o.Name)); } else { list.Add((o.Key, o)); } }
        away.AddRange(RosterOnly());
        if (!m.IsLocal && main.LocalMachineId is { } id) { if (f.Presence.Split(',').Contains(id) && f.Loopback() is { } lb) { list.Add((id, lb)); } else { away.Add((id, main.Local.Name)); } }
        return list;
    }

    // Asks again when that has changed since it last asked: a page opened while the relay was
    // still connecting, or this machine's loopback connecting after discovery stopped waiting,
    // would otherwise go on offering nothing until reloaded.
    void Rediscover()
    {
        if (!shown || machine is not { } m || sourcesBusy || SourcesKey(m) == sourcesAsked) { return; }
        _ = SourcesAsync(m, sourcesLoad);
    }

    // Every machine of the account, in LaunchViewModel.Machines.cs's order; those that cannot launch now say why.
    public IReadOnlyList<Choice> Machines { get; private set; } = [];
    // Launch is reachable while any machine is listed, even none able to launch: it says why, and
    // shows a View only one's folder-trust question.
    public bool Available => Machines.Count > 0;
    // Named even when it is the only one (ui.md 6.15 rule 2), so the person reads where it will run.
    public bool ShowMachines => Machines.Count > 0;
    Choice? selectedMachine;
    public Choice? SelectedMachine
    {
        get => selectedMachine;
        set
        {
            // An unavailable machine is never picked, though the one picked may become one.
            if (filling || value is null || value.Value == selectedMachine?.Value || value.Disabled) { return; }
            selectedMachine = value;
            wanted = value.Value;
            Raise();
            Target(main.MachineOf(value.Value));
        }
    }

    public string Title => machine is null ? "Start a session" : InspectOnly ? $"Waiting on {machine.Name}" : $"Start a session on {machine.Name}";

    // Why a machine takes nothing from other devices now (agent-ha-bridge runs there), as its
    // host says in hello; for this machine, as its status says.
    static string? ReadOnly(Machine m) => m.Host.Hello?.Machine.ReadOnly is { Length: > 0 } r ? r : m.IsLocal && m.Host.Status?.AgentHaBridge is { Length: > 0 } a ? a : null;

    // The machine shown does not take launches now, but is shown for a folder-trust question
    // that may be waiting on it, read-only.
    bool InspectOnly => machine is { } m && (!m.Host.Can(LaunchProtocol.Capability) || m.Offline);
    string Name => machine?.Name ?? "this machine";

    public IReadOnlyList<Choice> Resumes { get; private set; } = [];
    public IReadOnlyList<Choice> Agents { get; private set; } = [];
    public IReadOnlyList<Choice> Workspaces { get; private set; } = [];
    public IReadOnlyList<Choice> Models { get; private set; } = [];
    public IReadOnlyList<Choice> Efforts { get; private set; } = [];
    public IReadOnlyList<Choice> Contexts { get; private set; } = [];
    public IReadOnlyList<Choice> PermissionChoices { get; } = [new(LaunchProtocol.Ask, "Ask permission"), new(LaunchProtocol.AllowAll, "Allow all")];

    Choice? resume, agent, workspace, model, effort, context, permissions;
    // Copilot review (#8484): the session a resume asked for, from the press (Reload choices may drop it before the refusal comes) or
    // as a refusal named it, and whether a list has lost it since. Resume is then left unpicked, not quietly New session with the
    // first message still there, until the person picks again. A resume that started has left the list for that reason, so it ends there.
    string? refusedResume;
    bool resumeGone;
    public Choice? Resume
    {
        get => resume;
        set
        {
            if (!filling && value is not null) { refusedResume = null; resumeGone = false; }
            Pick(ref resume, value, redraw: true);
        }
    }
    public Choice? Agent { get => agent; set => Pick(ref agent, value, redraw: true); }
    public Choice? Workspace
    {
        get => workspace;
        // The Headless tick hides for a new worktree, and May start agents follows it.
        set { Pick(ref workspace, value); RaiseShowHeadless(); if (!filling) { SuggestFleetName(); } }
    }
    public Choice? Model { get => model; set => Pick(ref model, value); }
    public Choice? Effort { get => effort; set => Pick(ref effort, value); }
    public Choice? Context { get => context; set => Pick(ref context, value); }
    public Choice? Permissions { get => permissions; set { Pick(ref permissions, value); RaiseShowHeadless(); } }

    // Whether a quit would lose a launch being written (#7004), on this page or left for another.
    public bool HasDraft => prompt.Length > 0 || coordinatorRole.Length > 0 || fleetNameEdited && fleetName.Length > 0;

    public string Prompt
    {
        get => prompt;
        set
        {
            if (!Set(ref prompt, value ?? "")) { return; }
            Raise(nameof(CountText));
            Raise(nameof(CountTooLong));
        }
    }
    // The Role box (#4318): the job a person gives a coordinator session they launch (a lead, Quality, SRE, the Chief); a new session only.
    // The host records it so a coordinator can later resume a stuck worker. Blank sends nothing.
    public string CoordinatorRole { get => coordinatorRole; set => Set(ref coordinatorRole, value ?? ""); }
    public bool ShowCoordinatorRole => Resumed is null && Brought is null;
    // The Fleet name box: the name agents find the new session by (fleet tools, messaging). A headless session gets no other: its title is
    // its first prompt until it has one. A new session only; blank sends nothing. The host checks the rule and duplicates again. It starts with a
    // suggestion (LaunchViewModel.FleetName); what the person types stays.
    public string FleetName
    {
        get => fleetName;
        set { if (Set(ref fleetName, value ?? "")) { fleetNameEdited |= !suggesting; Raise(nameof(FleetNameError)); } }
    }
    // #9752: a host whose fleet names are off says so in launch.options; an older host says nothing, which means on.
    public bool ShowFleetName => Resumed is null && Brought is null && options?.FleetNames != false;
    // The "May start agents" tick (#2777): the launched session gets the agent launch scope. Shown only while the host says its agent launch switch is
    // on, for a new session. Ticked by default on every new launch (owner ruling, Dec 14: a coordinator launched without it had only read tools); the
    // person may untick it, and it is ticked again after a launch starts or is unconfirmed unless the person changed it since that launch went (the
    // next launch's choice). A failed send keeps the person's choice.
    public bool MayStartAgents { get => mayStartAgents; set { if (Set(ref mayStartAgents, value)) { mayStartAgentsEdited = true; } } }
    // #7218 F2: a headless session takes no agent launch scope (the host refuses one), so the tick hides while Headless is ticked; it keeps the
    // person's choice for a console launch.
    public bool ShowMayStartAgents => options?.AgentLaunch == true && Resumed is null && Brought is null && AgentOf(agent?.Value) is { Kind: not AgentKind.Codex }
        && !(ShowHeadless && headless);
    // The Headless tick (session-adoption.md section 4): the session runs under a keeper, its input its inbox, never a console. Shown only
    // while the host offers it, for a new Copilot session in a plain workspace (a new worktree is a console launch, so the tick hides there and
    // sends nothing). Ticked by default (owner decision, Dec 15) and ticked again after a launch starts; a failed send leaves it unticked, so
    // the next launch goes as a console session unless the person ticks it again.
    public bool Headless { get => headless; set { if (Set(ref headless, value)) { RaiseHeadless(); } } }
    void RaiseHeadless() { Raise(nameof(ShowMayStartAgents)); Raise(nameof(ShowFormsOff)); }
    void RaiseShowHeadless() { Raise(nameof(ShowHeadless)); Raise(nameof(ShowHeadlessNeedsAllowAll)); RaiseHeadless(); }
    // #8558: a headless session cannot answer permission prompts, so the host refuses a headless Ask launch; the tick shows only with the
    // permissions the machine names (launch.options headlessPermissions), as the PWA reads them. A host that names none holds it to nothing.
    bool HeadlessOffered => options?.Headless == true && Resumed is null && Brought is null && agent?.Value == "copilot"
        && options.Workspaces.FirstOrDefault(w => w.Label == workspace?.Value)?.Isolate != true;
    public bool ShowHeadless => HeadlessOffered && (options?.HeadlessPermissions is not { Length: > 0 } needs || permissions?.Value == needs);
    public bool ShowHeadlessNeedsAllowAll => HeadlessOffered && !ShowHeadless;
    // L1b: beside a ticked Headless tick while the host says the person's agents.headless.forms is off: that session's forms are cancelled.
    public bool ShowFormsOff => ShowHeadless && headless && options?.HeadlessForms == false;
    public string CountText
    {
        get
        {
            var n = Encoding.UTF8.GetByteCount(prompt);
            return n > LaunchProtocol.MaxPrompt * 0.8 ? $"{(n + 1023) / 1024} of {LaunchProtocol.MaxPrompt / 1024} KiB" : "";
        }
    }
    public bool CountTooLong => Encoding.UTF8.GetByteCount(prompt) > LaunchProtocol.MaxPrompt;
    public string PromptPlaceholder { get; private set; } = "What should the session do first? (optional)";

    public bool ShowForm => options is not null && !InspectOnly;
    public bool ShowResume { get; private set; }
    public bool ShowResumeIncomplete => ShowForm && options?.ResumableIncomplete is not null;
    public string ResumeIncompleteText => ResumeIncomplete(options?.ResumableIncomplete?.Reason);

    // Eng R5 (Dec 18): a host that could not read which sessions are running says so; any other reason reads as the deadline notice.
    // Copilot review (#8484): the cause is shown only as a bare type name; one that could carry a path or message is not.
    public static string ResumeIncomplete(string? reason) =>
        reason is not null && reason.StartsWith("unreadable: ", StringComparison.Ordinal) && BareTypeName().IsMatch(reason["unreadable: ".Length..])
            ? $"Can't check running sessions: {reason["unreadable: ".Length..]}. Reload choices to try again."
            : ResumeIncompleteNotice;
    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial System.Text.RegularExpressions.Regex BareTypeName();
    // The machines that did not answer: their sessions are not listed (#7708). One still being asked is not said.
    public bool ShowSourcesIncomplete => ShowForm && sourcesMissing.Count > 0;
    // On the UI thread: no ask under way, and the last one was asked with everything as it is now (tests).
    internal bool SourcesSettled => !sourcesBusy && machine is { } m && sourcesAsked == SourcesKey(m);
    public string SourcesIncompleteText => sourcesMissing.Select(s => s.Name).ToList() is { Count: > 0 } names
        ? $"Sessions on {(names.Count == 1 ? names[0] : $"{string.Join(", ", names[..^1])} and {names[^1]}")} are not listed: {(names.Count == 1 ? "it" : "they")} did not answer. Reload choices to try again."
        : "";
    public bool ShowWorkspace { get; private set; }
    public bool ShowModel { get; private set; }
    // Shown, and sent, whether or not Headless is ticked: a headless start applies its effort and context as a console one does (#8288, #8424).
    public bool ShowEffort => effortOffered;
    public bool ShowContext => contextOffered;
    bool effortOffered, contextOffered;
    // Kept for a machine shown only for its questions too: nothing else lists them again there, so
    // one answered at the machine, or a listing that failed, would stay until the page was left.
    public bool ShowReload => options is not null || error is not null;
    public string ReloadText => InspectOnly ? "Check again" : "Reload choices";
    public bool CanReload => !loading;

    public string Note { get; private set; } = "";
    public bool NoteWarns { get; private set; }
    public string Busy => !InspectOnly && options?.Busy is { Length: > 0 } b ? $"{Name} is busy: {Sentence(b)}" : "";

    public string StatusText { get; private set; } = "";
    public string Problem => problem;

    void SetProblem(string text)
    {
        if (problem == text) { return; }
        problem = text;
        Raise(nameof(Problem));
    }
    public Tone StatusTone { get; private set; }
    // Said assertively (ui.md 9.1 A6): a launch that failed, was refused or could not be sent stops the person and needs them to
    // act, whatever its tone (a host error or a still-headless refusal is a warning); progress and success are said politely.
    public bool StatusUrgent => StatusTone == Tone.Bad || State is "failed" or "refused";
    public bool CanLaunch => options is not null && !InspectOnly && !Pending;
    // Try again: a launch that could not be sent goes again with the same request; one the machine
    // reports failed (the agent did not start) goes as a new one, since the machine keeps the
    // failure as that request's outcome.
    public bool ShowResend => lost is null && (last?.State == DeliveryState.Failed || last is { State: DeliveryState.Done } d && OutcomeOf(d) == "failed")
        && lastMachine is { } m && main.AllMachines.Contains(m)
        // Only through the machine's own connection or the loopback in use: one retired by an
        // account switch is disposed, and a request sent through it would wait for ever.
        && (lastVia is null || lastVia == m || lastVia == watchedLoopback);
    public bool ShowOpen => lost is null && last is { State: DeliveryState.Done } e && Result(e)?.Session is not null;
    // What the last launch came to, for tests and the self-test: none, sending, waiting, failed or its outcome.
    public string State => lost is not null ? "unconfirmed" : last is not { } e ? "none" : e.State != DeliveryState.Done ? e.State.ToString().ToLowerInvariant() : e.Request == startedLate ? "started" : OutcomeOf(e);

    bool Pending => lost is null && last?.State is DeliveryState.Sending or DeliveryState.Waiting;

    void Pick(ref Choice? field, Choice? value, bool redraw = false, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        // A picker that lost its items while they were replaced says null: that is not a choice.
        if (filling || value is null || value == field) { return; }
        field = value;
        Raise(name);
        Remember(name, value);
        if (redraw) { Draw(); }
    }

    void MachinesUpdated()
    {
        WatchLoopback();
        foreach (var m in main.AllMachines.Where(m => !watching.ContainsKey(m)).ToList())
        {
            void Watch(Delivery d) => OnDelivery(m, d);
            watching[m] = Watch;
            m.Deliveries.Changed += Watch;
            // The machine shown reads its own notice again for its options (WatchOptions); that
            // notice is not counted again as one about what it hands on to others.
            if (!m.IsLocal)
            {
                Action notice = () => { if (m != machine) { OnSourceNotice(); } };
                noticing[m] = notice;
                m.Host.LaunchOptionsCache.Changed += notice;
            }
        }
        foreach (var (m, watch) in watching.Where(p => !main.AllMachines.Contains(p.Key)).ToList())
        {
            if (noticing.Remove(m, out var notice)) { m.Host.LaunchOptionsCache.Changed -= notice; }
            // An outcome already in, whose notice is still on its way, is handled before letting go.
            // One still on its way leaves with the machine (one that comes back is a new one, with no
            // memory of it), and the session may have started.
            if (m == lastMachine && lost is null && last is not null)
            {
                // Done or failed: shown as it ended, so the page is not left waiting on it.
                if ((lastVia ?? m).Deliveries.Get(Key) is { State: DeliveryState.Done or DeliveryState.Failed } final && final.Request == last.Request) { OnDelivery(m, final, lastVia); }
                else if (Pending)
                {
                    lost = $"Not confirmed: {m.Name} left before saying whether the launch started. Check at that machine before launching again.";
                }
            }
            m.Deliveries.Changed -= watch;
            watching.Remove(m);
        }
        WatchSessions();
        var list = MachineChoices();
        if (list.SequenceEqual(Machines))
        {
            // The same machines, but the one shown may have begun or stopped taking launches.
            if (InspectOnly != drawnInspect) { Draw(); } else { Show(); }
            Rediscover();
            return;
        }
        var wasReady = selectedMachine is { Disabled: false };
        Machines = list;
        filling = true;
        try { Raise(nameof(Machines)); }
        finally { filling = false; }
        Raise(nameof(Available));
        Raise(nameof(ShowMachines));
        // The machine picked stays picked while it is away, with its reason, and is ready again when
        // back (rule 2): only one no longer listed at all gives way, to the first that can launch.
        var keep = list.FirstOrDefault(c => c.Value == wanted) ?? list.FirstOrDefault(c => c.Value == selectedMachine?.Value)
            ?? list.FirstOrDefault(c => c.Why is null) ?? list.FirstOrDefault(c => !c.Disabled) ?? list.FirstOrDefault();
        // The same one, with its connection let go or a new one made, is targeted afresh: never another.
        var next = keep is null ? null : main.MachineOf(keep.Value);
        if (keep?.Value != selectedMachine?.Value || next != machine) { selectedMachine = keep; Target(next); }
        else
        {
            selectedMachine = keep;
            // Back, or connected at last, with no choices yet (a listing that failed while it was away).
            if (!wasReady && keep is { Disabled: false } && options is null && shown && !loading && machine is not null) { _ = RefreshAsync(); }
            if (InspectOnly != drawnInspect) { Draw(); }
        }
        Raise(nameof(SelectedMachine));
        Raise(nameof(Title));
        Show();
        Rediscover();
    }

    void Target(Machine? next)
    {
        // Saved even after a failed reload, when the picks are still in place though not shown.
        // A dropped transfer stays gone there, not New session on coming back (#9498).
        if (machine is { } was && (resumeGone || new[] { resume, agent, workspace, model, effort, context, permissions }.Any(c => c is not null)))
        {
            picked[was.Key] = new Picks(resume, agent, workspace, model, effort, context, permissions, permissionsSet, scope,
                new(seeded, StringComparer.Ordinal), new(gone, StringComparer.Ordinal), resumeGone);
        }
        machine = next;
        // B2 (#7697): what this machine answered last is drawn at once, never a blank form; RefreshAsync says whether to ask again.
        options = next?.Host.LaunchOptionsCache.Options is { } cached ? Known(cached) : null;
        WatchOptions(next);
        StopBusy();
        localTrust = null;
        sources = [];
        sourcesKnown = false;
        // The last target's silent machines are not this one's (Copilot review, #9499).
        sourcesMissing = sourcesPending = [];
        sourcesAsked = null;
        error = null;
        SetProblem("");
        refusedResume = null;
        resumeGone = false;
        sourcesLoad = ++loads;
        loading = false;
        // Another machine's choices: nothing picked on the last one carries over but the prompt.
        // What was picked on this one before is kept, for as far as it is still offered (Draw).
        // Else what was remembered there from an earlier run (LaunchViewModel.Memory).
        if (next is not null && picked.TryGetValue(next.Key, out var p))
        {
            seeded.Clear();
            gone.Clear();
            foreach (var (k, v) in p.Seeded) { seeded[k] = v; }
            foreach (var (k, v) in p.Gone) { gone[k] = v; }
            fresh = false;
            resumeGone = p.ResumeGone;
            (resume, agent, workspace, model, effort, context, permissions, permissionsSet, scope) =
                (p.Resume, p.Agent, p.Workspace, p.Model, p.Effort, p.Context, p.Permissions, p.PermissionsSet, p.Scope);
        }
        else
        {
            resume = agent = workspace = model = effort = context = permissions = null;
            permissionsSet = false;
            scope = "";
            seeded.Clear();
            gone.Clear();
            fresh = true;
        }
        Raise(nameof(Title));
        Draw();
        Show();
        if (machine is not null && shown) { _ = RefreshAsync(force: false); }
    }

    // The shown machine's notices (B2): while the page is shown, a change is asked for at once; otherwise it is asked for when it opens.
    LaunchOptionsCache? watchedOptions;
    void WatchOptions(Machine? next)
    {
        if (watchedOptions is { } was) { was.Changed -= OnOptionsChanged; }
        watchedOptions = next?.Host.LaunchOptionsCache;
        if (watchedOptions is { } now) { now.Changed += OnOptionsChanged; }
    }

    // The shown machine's notice is about its own choices, not what the others hand on: they are not read again (Copilot review, #9498).
    void OnOptionsChanged() => ui.Post(() => { if (shown && machine is not null) { _ = RefreshAsync(others: false); } });

    // The page was opened: a workspace approved, an agent installed or a session ended since.
    public void Opened()
    {
        shown = true;
        // How long ago an offline machine was seen, as of now.
        MachinesUpdated();
        if (machine is not null && !loading) { _ = RefreshAsync(force: false); }
    }

    // Left for another page: the choices are asked for again when it is opened (a host that announces its changes only if one came),
    // not as machines come and go meanwhile. launch.options is costly at the host (profiles, resumable folders).
    public void Closed()
    {
        shown = false;
        StopBusy();
    }

    // force: false (the page opened, or another machine picked) takes the held answer while it is fresh (LaunchOptionsCache); every
    // other reason (a launch's outcome, a trust answer, a busy machine's wait) asks the machine again.
    // everywhere (Reload) also reads every other machine's sessions again, fresh or not (Copilot review, #9498).
    // others: false leaves what the other machines offer as it is.
    public async Task RefreshAsync(bool force = true, bool everywhere = false, bool others = true)
    {
        var m = machine;
        if (m is null) { return; }
        var load = ++loads;
        loading = true;
        error = null;
        Draw();
        // The other machines' sessions are added when they arrive: asking each takes a handshake,
        // and one slow to answer must not hold up this machine's own choices.
        if (others) { sourcesLoad = load; _ = SourcesAsync(m, load, everywhere); } else { Rediscover(); }
        LaunchOptions? got = null;
        string? failed = null;
        var cache = m.Host.LaunchOptionsCache;
        if (!force && cache.Fresh(m.Host.Can(LaunchProtocol.Notice)) && cache.Options is { } held) { got = Known(held); }
        else
        {
            try
            {
                var asked = cache.Generation;
                var read = await m.Host.ReadAsync<LaunchOptions>(LaunchProtocol.Options, timeout: OptionsTimeout);
                cache.Offer(read, asked);
                got = Known(read);
            }
            catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or JsonException) { cache.Failed(); failed = e.Message; }
        }
        // This machine's pipe lists its folder-trust questions read-only: whether this app may
        // answer one is its host's word through the relay.
        var trust = m.IsLocal ? await LocalTrustAsync(got, force) : null;
        var done = new TaskCompletionSource();
        ui.Post(() =>
        {
            if (load == loads && m == machine)
            {
                loading = false;
                localTrust = trust;
                // A reload that fails says so, rather than leaving choices that may be out of date.
                if (got is not null) { options = got; Listed(m, load); } else { options = null; error = failed; }
                Draw();
                ArmBusy(m);
            }
            done.SetResult();
        });
        await done.Task;
    }

    // Read from each machine's kept-link cache (Transfers.FromCachesAsync), so a machine coming or
    // going re-asks no other (#7697).
    async Task SourcesAsync(Machine m, int load, bool force = false)
    {
        var run = 0;
        string? key = null, deps = null;
        var start = new TaskCompletionSource();
        ui.Post(() => { run = ++sourcesRun; sourcesBusy = true; key = SourcesKey(m); deps = SourcesDeps(m); start.SetResult(); });
        await start.Task;
        var got = new TransferSources([], []);
        // Only an answer asked with everything up is an answer: one while the relay or the machine
        // (for this one, its loopback) is down says nothing about what there is, and taking it would
        // drop a session picked to bring over; it is asked again once they are back.
        var definitive = false;
        List<(string, Machine)> from = [];
        List<(string, string)> away = [];
        if (main.Fleet is { } f && DeviceOf(m) is not null)
        {
            if (m.IsLocal)
            {
                // This machine takes transfers only through the relay: its own host is asked there.
                var lb = f.Loopback();
                if (lb is not null)
                {
                    ui.Post(WatchLoopback);
                    try { await lb.Host.WhenConnectedAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
                    catch (TimeoutException) { }
                }
            }
            var takes = new TaskCompletionSource<bool>();
            ui.Post(() =>
            {
                key = SourcesKey(m);
                deps = SourcesDeps(m);
                definitive = f.State == FleetState.Connected && (m.IsLocal ? watchedLoopback : m)?.Host.State == LinkState.Connected;
                from = SourcesFor(f, m, away);
                takes.SetResult(TakesTransfers(m));
            });
            // What has answered is offered as it comes, before the slowest machine has (Copilot review, #8837): added to what the page
            // already offers, never in place of it, as one still being asked may hold a session picked. The last answer replaces it.
            void Partly(IReadOnlyList<TransferSource> so) => ui.Post(() =>
            {
                if (run != sourcesRun || load != sourcesLoad || m != machine || !definitive || SourcesDeps(m) != deps) { return; }
                sources = [.. so, .. sources.Where(s => so.All(x => x.HostId != s.HostId))];
                if (options is not null) { Draw(); }
            });
            if (await takes.Task) { got = await Transfers.FromCachesAsync(f, from, SourcesDeadline, main.Time, Partly, force); got = got with { Missing = [.. away, .. got.Missing] }; }
        }
        ui.Post(() =>
        {
            // A later run, or another account since, has the say.
            if (run != sourcesRun) { return; }
            sourcesBusy = false;
            sourcesAsked = key;
            if (load != sourcesLoad || m != machine) { return; }
            // Taken only if nothing it depends on changed while it was asked: the relay dropping
            // meanwhile leaves an empty or partial answer, which would drop a session picked.
            if (definitive && SourcesDeps(m) == deps)
            {
                // A machine that did not answer this time keeps what it offered before, so a session picked from it stays picked (Copilot review, #9498).
                HashSet<string> silent = [.. got.Missing.Concat(got.Pending).Concat(away).Select(s => s.Item1)];
                sources = [.. got.Found, .. sources.Where(s => silent.Contains(s.HostId) && got.Found.All(x => x.HostId != s.HostId))];
                sourcesMissing = got.Missing;
                sourcesPending = got.Pending;
                sourcesKnown = true;
                unanswered = silent;
                if (options is not null) { Draw(); }
            }
            // Something it depends on changed while it was asked: ask again, now.
            Rediscover();
        });
    }

    // An agent or launcher this app does not know cannot be launched from it, so it is left out.
    static LaunchOptions Known(LaunchOptions o) => o with
    {
        Agents = [.. o.Agents.Where(a => LaunchProtocol.Agents.Contains(a.Id))],
        Resumable = [.. o.Resumable.Where(r => LaunchProtocol.Agents.Contains(r.Launcher))],
    };

    LaunchAgent? AgentOf(string? id) => options?.Agents.FirstOrDefault(a => a.Id == id);
    ResumableSession? Resumed => options?.Resumable.FirstOrDefault(r => r.Id == resume?.Value && r.Id.Length > 0);

    // A session picked from another machine ("@<host>/<id>"), and the machine.
    (TransferSource From, ResumableSession Session)? Brought
    {
        get
        {
            if (resume?.Value is not { Length: > 1 } v || v[0] != '@' || v.IndexOf('/') is var slash && slash < 0) { return null; }
            var host = v[1..slash];
            var id = v[(slash + 1)..];
            return sources.FirstOrDefault(s => s.HostId == host) is { } s && s.Resumable.FirstOrDefault(r => r.Id == id) is { } r ? (s, r) : null;
        }
    }

    // Whether the machine shown takes sessions from the others: its own host's word, through the
    // relay for this machine (whose pipe never offers it).
    bool TakesTransfers(Machine m) => m.IsLocal ? watchedLoopback?.Host.Can(TransferProtocol.Capability) == true : m.Host.Can(TransferProtocol.Capability);

    string? DeviceOf(Machine m) => m.IsLocal ? main.LocalMachineId : m.Key;

    // Keeps what was picked if it is still offered, else the machine's preference, else the first.
    static Choice? Keep(IReadOnlyList<Choice> list, Choice? current, string? preferred) =>
        list.FirstOrDefault(c => c.Value == current?.Value) ?? list.FirstOrDefault(c => c.Value == preferred) ?? list.FirstOrDefault();

    // The choices for a model, effort or context: the agent's own default first, then what the
    // machine offers, with its configured default among them.
    static List<string> Tuning(IReadOnlyList<string>? values, string? preferred)
    {
        var list = (values ?? []).ToList();
        if (!string.IsNullOrEmpty(preferred) && !list.Contains(preferred)) { list.Insert(0, preferred); }
        return list;
    }

    // Whether the page was last drawn read-only, to see that change.
    bool drawnInspect;

    void Draw()
    {
        var o = options;
        drawnInspect = InspectOnly;
        // Set again by the drawing of a form with no folder to launch in, on this machine only (#7964).
        ShowApproveFolder = false;
        filling = true;
        try
        {
            if (InspectOnly)
            {
                Resumes = Agents = Workspaces = Models = Efforts = Contexts = [];
                ShowResume = ShowWorkspace = ShowModel = false; effortOffered = contextOffered = false;
                Note = machine is { } m && ReadOnly(m) is { } why
                    ? $"Sessions can't be started on {Name} now: {Words.Sentence(Words.ReadOnlyReason(why))} {Words.ReadOnlyApprovals}"
                    : $"Sessions can't be started on {Name} now.";
                NoteWarns = true;
            }
            else if (o is null)
            {
                Resumes = Agents = Workspaces = Models = Efforts = Contexts = [];
                ShowResume = ShowWorkspace = ShowModel = false; effortOffered = contextOffered = false;
                Note = machine is null ? "" : error is not null ? $"Couldn't get the choices from {Name}: {Sentence(error)}" : $"Getting the choices from {Name}…";
                NoteWarns = error is not null;
            }
            else
            {
                if (fresh && Prefs is not null) { fresh = false; SeedMachine(machine); }
                // Newest first, whichever machine they are on (#7708).
                var away = sources.SelectMany(s => s.Resumable.Select(r => (r.UpdatedAt, Choice: new Choice($"@{s.HostId}/{r.Id}", $"{r.Title} · on {s.MachineName}"))))
                    .OrderByDescending(p => p.UpdatedAt).Select(p => p.Choice).ToList();
                // The options can answer before the other machines do: a session picked from one
                // on an earlier visit stays picked until its machine has, rather than becoming "New
                // session" (and launching one); so does one from a machine that did not answer.
                if (resume is { Value: ['@', ..] } waiting && away.All(c => c.Value != waiting.Value)
                    && ((!sourcesKnown && sources.All(s => !waiting.Value.StartsWith($"@{s.HostId}/", StringComparison.Ordinal)))
                        || unanswered.Contains(waiting.Value[1..waiting.Value.IndexOf('/')]))) { away.Add(waiting); }
                Resumes = [new Choice("", "New session"), .. o.Resumable.Select(r => new Choice(r.Id, $"{r.Title}{(r.Workspace is { Length: > 0 } w ? $" · {w}" : "")}")), .. away];
                var kept = Keep(Resumes, resume, "");
                if (refusedResume is { } r && resume?.Value == r && kept?.Value != r) { resumeGone = true; }
                // A picked transfer a refresh dropped waits for a pick rather than becoming New session (#9498).
                if (resume is { Value: ['@', ..] } t && kept?.Value != t.Value) { resumeGone = true; }
                resume = resumeGone ? null : kept;
                var resumed = Resumed;
                var brought = Brought;
                // A session runs in an agent of its own kind, here as where it was.
                var kind = resumed?.Agent ?? brought?.Session.Agent;
                Agents = [.. o.Agents.Where(a => kind is null || a.Kind == kind).Select(a => new Choice(a.Id, a.Label))];
                agent = Keep(Agents, agent, resumed?.Launcher ?? brought?.Session.Launcher ?? o.Defaults.Agent);
                Checked(nameof(Agent), agent, kind is null);
                var a = AgentOf(agent?.Value);
                Workspaces = [.. o.Workspaces.Select(w => new Choice(w.Label, w.Isolate == true ? $"{w.Label} (new worktree)" : w.Label))];
                workspace = Keep(Workspaces, workspace, o.Defaults.Workspace);
                Checked(nameof(Workspace), workspace, resumed is null && o.Workspaces.Count > 0);
                // Model, effort and context were picked for an agent: another agent starts
                // from what was remembered for it on this machine, else its own defaults.
                var same = scope == (a?.Id ?? "");
                scope = a?.Id ?? "";
                var (m0, e0, c0) = same ? (model, effort, context) : SeedAgent(a?.Id);
                (Models, model, ShowModel) = Axis(a?.Models, a?.Defaults?.Model, m0);
                (Efforts, effort, effortOffered) = Axis(a?.Efforts, a?.Defaults?.Effort, e0);
                (Contexts, context, contextOffered) = Axis(a?.Contexts, a?.Defaults?.Context, c0);
                // Checked even when the agent stops offering the whole axis: its note says why the value isn't sent.
                Checked(nameof(Model), model);
                Checked(nameof(Effort), effort);
                Checked(nameof(Context), context);
                // Allow all unless Ask was picked (rule 4): the host's default no longer decides.
                if (!permissionsSet || permissions is null)
                {
                    permissions = PermissionChoices.First(p => p.Value == LaunchProtocol.AllowAll);
                    permissionsSet = true;
                }
                ShowResume = resumeGone || o.Resumable.Count > 0 || away.Count > 0;
                ShowWorkspace = resumed is null && o.Workspaces.Count > 0;
                PromptPlaceholder = a?.NeedsPrompt == true && resumed is null && brought is null ? $"{a.Label} starts on a first message: what should it do?" : "What should the session do first? (optional)";
                var noAgent = o.Agents.Count == 0;
                var noWorkspace = resumed is null && o.Workspaces.Count == 0;
                NoteWarns = noAgent || noWorkspace;
                ShowApproveFolder = noWorkspace && ApprovesHere && !InspectOnly;
                Note = noAgent ? $"No agent is installed on {Name}: install Copilot, Claude or Codex there."
                    : noWorkspace ? ApprovesHere ? $"No approved folders on {Name}." : $"No approved folders on {Name}. {char.ToUpperInvariant(WorkspaceApprovalHint[0])}{WorkspaceApprovalHint[1..]}."
                    : resumeGone ? "The session picked to resume is no longer offered. Pick New session or another session to resume."
                    : brought is { } b ? $"This copies the session's whole conversation, with its checkpoints and files, from {b.From.MachineName} to {Name}, where it opens as a new session in the workspace picked. It stays on {b.From.MachineName} as it was."
                    : resume is { Value: ['@', ..] } ? "Looking for that session on the account's other machines…"
                    : resumed is not null ? "A resumed session reopens in its own folder." : "";
            }
        }
        finally { filling = false; }
        SuggestFleetName();
        foreach (var p in new[] { nameof(Resumes), nameof(Resume), nameof(Agents), nameof(Agent), nameof(Workspaces), nameof(Workspace),
            nameof(Models), nameof(Model), nameof(Efforts), nameof(Effort), nameof(Contexts), nameof(Context), nameof(Permissions),
            nameof(AgentNote), nameof(WorkspaceNote), nameof(ModelNote), nameof(EffortNote), nameof(ContextNote), nameof(PermissionsNote),
            nameof(ShowForm), nameof(ShowResume), nameof(ShowResumeIncomplete), nameof(ResumeIncompleteText), nameof(ShowSourcesIncomplete), nameof(SourcesIncompleteText), nameof(ShowWorkspace), nameof(ShowCoordinatorRole), nameof(ShowFleetName), nameof(FleetNamesOffText), nameof(FleetNameError), nameof(ShowMayStartAgents), nameof(ShowHeadless), nameof(ShowHeadlessNeedsAllowAll), nameof(ShowFormsOff), nameof(ShowModel), nameof(ShowEffort), nameof(ShowContext),
            nameof(ShowReload), nameof(ReloadText), nameof(CanReload), nameof(Note), nameof(NoteWarns), nameof(ShowApproveFolder), nameof(Busy), nameof(PromptPlaceholder), nameof(Title) })
        {
            Raise(p);
        }
        Show();
    }

    static (IReadOnlyList<Choice>, Choice?, bool) Axis(IReadOnlyList<string>? values, string? preferred, Choice? current)
    {
        var list = Tuning(values, preferred);
        IReadOnlyList<Choice> choices = [new Choice(AgentDefault, "Agent default"), .. list.Select(v => new Choice(v, v))];
        return (choices, Keep(choices, current, preferred ?? AgentDefault), list.Count > 0);
    }

    // session.launch's settings, as picked. Model, effort and context go whenever they are
    // offered: "" is the agent's own default, which the picker offers beside the machine's.
    public LaunchRequest Settings()
    {
        var resumed = Resumed;
        var brought = Brought;
        var a = AgentOf(agent?.Value);
        return new LaunchRequest
        {
            // The command is signed at the press (Launch), for the machine the session is on.
            Transfer = brought is { } b ? new LaunchTransfer { From = b.From.HostId, Session = b.Session.Id } : null,
            Request = "",
            Agent = agent?.Value,
            Permissions = permissions?.Value,
            Resume = resumed?.Id,
            Workspace = resumed is null ? workspace?.Value : null,
            // A profile is not an account (#7720, ui.md 6.15 rule 6): none is sent, so the session gets the machine's default profile.
            Model = ShowModel ? model?.Value : null,
            Effort = ShowEffort ? effort?.Value : null,
            Context = ShowContext ? context?.Value : null,
            Prompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt,
            CoordinatorRole = ShowCoordinatorRole && !string.IsNullOrWhiteSpace(coordinatorRole) ? coordinatorRole.Trim() : null,
            FleetName = ShowFleetName && !string.IsNullOrWhiteSpace(fleetName) ? fleetName : null,
            AgentScope = ShowMayStartAgents && mayStartAgents ? AgentProtocol.ScopeReadReplyLaunch : null,
            Headless = ShowHeadless && headless ? true : null,
        };
    }

    public void Launch() => Launch(bypass: false);
    bool lastBypass;

    // #1008: whether this launch meets Claude's Bypass Permissions warning, and the machine takes this app's yes to it (launch.options'
    // bypass), as the PWA's asksBypass: a new launch only, not a resumed or transferred one (v1-launch.md). A yes the machine would not
    // take refuses the whole launch, so it is asked for only then.
    public bool AsksBypass => options?.Bypass == true && agent?.Value == "claude" && permissions?.Value == LaunchProtocol.AllowAll && !(ShowHeadless && headless)
        && Resumed is null && Brought is null;
    public static string BypassWarning => TrustProtocol.BypassWarning;
    bool bypassAsking;

    // Launch, first showing Claude's own warning whole where AsksBypass: confirm gets the words that introduce it and answers whether the
    // person chose Yes, I accept. Their yes is signed for the launch's request as it goes (TrustProtocol.Bypass); No launches nothing.
    public async Task LaunchAsync(Func<string, Task<bool>> confirm)
    {
        if (bypassAsking) { return; }
        if (!AsksBypass || machine is not { } m) { Launch(); return; }
        var asked = JsonSerializer.Serialize(Settings(), ProtocolJson.Options);
        bool yes;
        bypassAsking = true;
        try { yes = await confirm($"Claude on {m.Name} starts with Allow all, and shows this warning first. Your answer here is its answer there:"); }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException) { yes = false; }
        finally { bypassAsking = false; }
        if (!yes) { SetProblem("Not launched: Claude's Bypass Permissions warning was not accepted."); return; }
        // Compared as sent: its lists are new each time.
        if (!ReferenceEquals(machine, m) || !AsksBypass || JsonSerializer.Serialize(Settings(), ProtocolJson.Options) != asked) { SetProblem("Not launched: the launch changed while Claude's warning was open; press Launch again."); return; }
        Launch(bypass: true);
    }

    void Launch(bool bypass)
    {
        var m = machine;
        if (m is null || options is not { } o || InspectOnly || Pending) { return; }
        var launch = Settings();
        var a = AgentOf(launch.Agent);
        var problem = (launch.Agent is null ? "no agent is installed on this machine" : null)
            ?? (resumeGone ? "the session picked to resume is no longer offered; pick New session or another session to resume" : null)
            // A session from another machine not found (yet) is never launched as a new one.
            ?? (resume is { Value: ['@', ..] } && launch.Transfer is null ? "the session picked on another machine is still being looked for; try again in a moment" : null)
            ?? (launch.Resume is null && launch.Workspace is null
                ? o.Workspaces.Count > 0 ? "pick a workspace" : $"no approved folder on {Name}; {WorkspaceApprovalHint}"
                : null)
            ?? (launch.Transfer is not null && !TakesTransfers(m) ? "this machine does not take sessions from other machines now" : null)
            ?? (launch.Headless == true && o.Workspaces.FirstOrDefault(w => w.Label == launch.Workspace)?.Isolate == true
                ? "a headless session runs in an approved folder itself, not a new worktree; pick another workspace or untick Headless" : null)
            ?? (launch.FleetName is { } named ? FleetNameProblem(named) : null);
        if (problem is not null)
        {
            SetProblem($"Not launched: {Sentence(problem)}");
            return;
        }
        TransferSource? from = null;
        var via = m;
        if (launch.Transfer is not null)
        {
            // Signed before the request is measured: its command is part of what the host measures.
            from = Brought!.Value.From;
            if (m.IsLocal && watchedLoopback is null) { SetProblem("Not launched: this machine takes sessions from others only through the relay, which it is not connected to now."); return; }
            via = m.IsLocal ? watchedLoopback! : m;
            if (Signed(launch, from, m) is not { } signed) { SetProblem($"Not launched: couldn't sign the request for {from.MachineName}."); return; }
            launch = signed;
        }
        // Measured with a request id of the length Deliveries gives it, and a yes signed as one for it will be.
        var sized = launch with { Request = Guid.Empty.ToString(), Bypass = bypass ? SignBypass(m, via, Guid.Empty.ToString()) : null };
        if (bypass && sized.Bypass is null) { SetProblem($"Not launched: couldn't sign the yes to Claude's warning for {m.Name}; it is answered through the relay."); return; }
        problem = LaunchProtocol.Check(sized)
            ?? (a?.NeedsPrompt == true && launch.Resume is null && launch.Transfer is null && launch.Prompt is null ? $"{a.Label} starts its session only on a first message; give it a prompt" : null)
            // The host measures the request as sent, where quotes and backslashes count twice.
            ?? (JsonSerializer.SerializeToUtf8Bytes(sized, ProtocolJson.Options).Length > LaunchProtocol.MaxRequest
                ? $"the prompt is too long once sent (over {LaunchProtocol.MaxRequest / 1024} KiB); shorten it, and send the rest once the session has started" : null);
        if (problem is not null)
        {
            SetProblem($"Not launched: {Sentence(problem)}");
            return;
        }
        SetProblem("");
        lost = null;
        refusedResume = launch.Resume;
        lastMachine = m;
        lastVia = via;
        lastSource = from;
        lastName = m.Name;
        lastAgent = AgentOf(launch.Agent)?.Label;
        last = null;
        mayStartAgentsEdited = false;
        // No request is ever replayed to a host that restarted meanwhile: it remembers requests in
        // memory only, so a second copy could start a second session.
        lastBypass = bypass;
        Submit(via, launch, bypass ? m : null);
    }

    // A launch that started took what it was sent with, so the next does not send it again: its prompt and role while the prompt is
    // unchanged (one typed since stays), and its fleet name, held by that session now, so a second launch under it would be refused.
    void WentWith(string? sentPrompt, string? sentFleetName)
    {
        if ((string.IsNullOrWhiteSpace(prompt) ? null : prompt) == sentPrompt) { Prompt = ""; CoordinatorRole = ""; }
        FleetNameWent(sentFleetName);
    }

    // The host's rule (FleetNames.IsValidName).
    static bool ValidFleetName(string name) => name.Length is > 0 and <= 64
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '_' or '.' or '+' or '(' or ')' or '-');

    // Signed once per press, for five minutes: a resend of that launch carries the same command,
    // which the machine the session is on acts on once.
    LaunchRequest? Signed(LaunchRequest launch, TransferSource from, Machine target) =>
        DeviceOf(target) is { } to && main.Fleet?.SignTransfer(from, launch.Transfer!.Session, to) is { } command
            ? launch with { Transfer = launch.Transfer with { Command = command } } : null;

    // #1008: the yes to Claude's warning, for the machine the session starts on, through the channel the launch goes by.
    SignedCommand? SignBypass(Machine target, Machine via, string request) =>
        DeviceOf(target) is { } id ? main.Fleet?.SignBypass(via.Host.PeerKey, id, request) : null;

    // #9099: one yes per request. Every attempt of a request, and Try again, which sends the same request, carries the yes first
    // signed for it: signed again, its time and MAC would change, and the request would go with two consents. A new request
    // (another launch, or one sent again after a restart) is signed anew. One launch is in flight at a time (Key).
    (Machine Machine, string Request, SignedCommand Signed)? bypassSigned;

    SignedCommand? SignedBypass(Machine target, Machine via, string request)
    {
        if (bypassSigned is { } s && ReferenceEquals(s.Machine, target) && s.Request == request) { return s.Signed; }
        var signed = SignBypass(target, via, request);
        if (signed is not null) { bypassSigned = (target, request, signed); }
        return signed;
    }

    Func<string, object> Data(LaunchRequest launch, Machine via, Machine? bypassFor) => request => launch with
    {
        Request = request,
        Bypass = bypassFor is null ? null : SignedBypass(bypassFor, via, request) ?? throw new HostNotRunningException($"not connected to {bypassFor.Name} through the relay"),
    };

    void Submit(Machine m, LaunchRequest launch, Machine? bypassFor = null)
    {
        var transfer = launch.Transfer is not null;
        late = null;
        var sent = m.Deliveries.Submit(Key, LaunchProtocol.Launch, Data(launch, m, bypassFor), _ => false, payload: launch, replayAfterRestart: false,
            timeout: transfer ? Transfers.LaunchTimeout : LaunchTimeout, resendOnBusy: false, giveUp: transfer ? Transfers.GiveUp : null);
        // Held (the machine went offline under the page, #269): nothing went, so there is nothing to
        // confirm.
        if (sent.Outcome == Deliveries.Held) { SetProblem($"Not launched: {Sentence(sent.Reason ?? "the machine is offline")}"); return; }
        // Submit returns its first snapshot; the delivery may already have moved on (no connection:
        // waiting), and that newer state is the one to show.
        last = m.Deliveries.Get(Key) is { } now && now.Request == sent.Request ? now : sent;
        Show();
    }

    public void Resend()
    {
        if (!ShowResend || lastMachine is not { } m || last is not { Payload: LaunchRequest launch } e || lastVia is not { } via) { return; }
        if (e.State == DeliveryState.Done)
        {
            // A new request: a transfer's command was spent on the last one, so it is signed again.
            if (launch.Transfer is not null)
            {
                if (lastSource is not { } from || Signed(launch, from, m) is not { } again) { SetProblem("Not launched: couldn't sign the request again; pick the session and press Launch."); return; }
                launch = again;
            }
            Submit(via, launch, lastBypass ? m : null);
        }
        else { via.Deliveries.Resend(Key, LaunchProtocol.Launch, Data(launch, via, lastBypass ? m : null)); }
    }

    // The new session's card, which may arrive after the outcome.
    public void OpenSession()
    {
        if (lost is null && lastMachine is { } m && last is { } e) { Open(m, e); }
    }

    void Open(Machine m, Delivery e)
    {
        if (Result(e)?.Session is { } id) { main.Open(m.Key, id, untilItArrives: true, focus: true); }
    }

    // via: the Deliveries it came from, when not m's own (this machine's loopback).
    void OnDelivery(Machine m, Delivery d, Machine? via = null)
    {
        if (d.Key.StartsWith(TrustKey, StringComparison.Ordinal)) { OnTrustDelivery(m, d); return; }
        if (d.Key != Key) { return; }
        if (d.State == DeliveryState.Failed) { Headless = false; }
        if (m == lastMachine && (via ?? m) == lastVia && (last is null || d.Request == last.Request)) { last = d; Show(); }
        if (d.State != DeliveryState.Done || handled == d.Request) { return; }
        handled = d.Request;
        if (m == lastMachine) { SeenResult(m, d); }
        var outcome = OutcomeOf(d);
        // A launch that started an agent now asking about its folder: the question, and the prompt
        // that went with it. A later busy launch naming it does not replace it.
        if (outcome == "unconfirmed" && Result(d)?.Trust is { } asking && d.Payload is LaunchRequest went) { askedBy[m.Key] = (asking, went.Prompt, went.FleetName, d.Request); }
        FollowLate(m, d);
        if (outcome is "started" or "unconfirmed" && !mayStartAgentsEdited) { Set(ref mayStartAgents, true, nameof(MayStartAgents)); }
        if (outcome is "started" or "unconfirmed") { Headless = true; }
        // A refusal unticks it as a failed send does (a full headless store refuses until the host's options say so): the next press is typed.
        if (outcome == "refused") { Headless = false; if (m == lastMachine) { NextStep(m, d); } }
        if (outcome == "refused" && m == machine && d.Payload is LaunchRequest { Resume: { } refused }) { refusedResume = refused; }
        if (outcome is "started" or "unconfirmed" && m == machine && d.Payload is LaunchRequest { Resume: { } resumed } && resumed == refusedResume) { refusedResume = null; resumeGone = false; }
        if (outcome == "started")
        {
            // Only the prompt that went: one typed since for the next launch stays.
            if (d.Payload is LaunchRequest sent) { WentWith(sent.Prompt, sent.FleetName); }
            Open(m, d);
        }
        // What it offers has changed: a resumed session is no longer resumable, a worktree counts.
        // An outcome naming a folder-trust question (a busy one, say) is listed again too: whether
        // this app may answer it is the machine's listing's word, for this machine through the relay.
        // A refused resume may mean the Resume list offered a session it should not have (Copilot review, #8484).
        if (m == machine && shown && (outcome is "started" or "unconfirmed" || Result(d)?.Trust is not null || outcome == "refused" && (StillHeadless(d) is not null || d.Payload is LaunchRequest { Resume: not null }))) { _ = RefreshAsync(); }
    }

    // An outcome this app does not know may still mean a session started, so it reads as
    // unconfirmed: check before launching again.
    static string OutcomeOf(Delivery e) => e.Outcome is "started" or "busy" or "refused" or "failed" or "unconfirmed" ? e.Outcome : "unconfirmed";

    static LaunchResult? Result(Delivery e)
    {
        if (e.Result.ValueKind != JsonValueKind.Object) { return null; }
        try { return Received.Read<LaunchResult>(e.Result); }
        catch (JsonException) { return null; }
    }

    void Show()
    {
        var (text, tone) = lost is not null ? (lost, Tone.Warn) : last is { } e ? Describe(e, lastName, startedLate: e.Request == startedLate, agentLabel: lastAgent) : ("", Tone.None);
        // Only a change is news: the status line is announced to screen readers whenever it is
        // raised, and this runs on every update of any machine.
        if (text != StatusText || tone != StatusTone)
        {
            (StatusText, StatusTone) = (text, tone);
            Raise(nameof(StatusText));
            Raise(nameof(StatusTone));
        }
        foreach (var p in new[] { nameof(CanLaunch), nameof(ShowResend), nameof(ShowOpen), nameof(State) }) { Raise(p); }
        DrawTrust();
    }

    // What a launch's progress or outcome says (describeLaunch in the PWA). startedLate: an
    // unconfirmed one whose session has since appeared (LaunchViewModel.Late.cs).
    public static (string Text, Tone Tone) Describe(Delivery e, string? machineName, bool startedLate = false, string? agentLabel = null)
    {
        var on = string.IsNullOrEmpty(machineName) ? "" : $" on {machineName}";
        switch (e.State)
        {
            case DeliveryState.Sending when e.Payload is LaunchRequest { Transfer: not null }:
                return ($"Bringing the session over and starting it{on}… A long session can take a few minutes.", Tone.Progress);
            case DeliveryState.Sending:
                return ($"Starting the session{on}… This waits for it to start, up to a minute.", Tone.Progress);
            case DeliveryState.Waiting:
                return ($"Waiting for the connection to the machine{on}. The launch goes as soon as it is back.", Tone.Progress);
            case DeliveryState.Failed:
                // An error from the host does not say the launch never ran: the error can come after.
                return ($"{NameOr(machineName)} returned an error: {Sentence(e.Reason ?? "no reason given")} The launch may have started: check at the machine before launching again.{Again(e, machineName)}", Tone.Warn);
        }
        var how = Result(e)?.Launched?.Worktree == true ? " in a new worktree" : "";
        return (startedLate && e.State == DeliveryState.Done ? "started" : OutcomeOf(e)) switch
        {
            "started" => (Result(e)?.Launched?.Transfer is not null ? $"Session brought over and started{how}. The original is still on its machine." : $"Session started{how}.", Tone.Ok),
            // Also said here when the launch may never have gone (no reply, a host that restarted).
            "unconfirmed" => ($"Not confirmed whether the session started{(e.Reason is { } r ? $": {Sentence(r)}" : ".")} Check {NameOr(machineName, "at the machine")} before launching again.", Tone.Warn),
            // A resume the host holds back while its discovery is held (#1064): the waiting form, not a refusal.
            "busy" when e.Payload is LaunchRequest { Resume: not null } && e.Reason is { } w && w.StartsWith("Held:", StringComparison.Ordinal)
                => ($"{(string.IsNullOrEmpty(machineName) ? "The machine" : machineName)} is still finding its sessions. Try Launch again in a moment.", Tone.Progress),
            "busy" => (BusyText(e.Reason), Tone.Warn),
            "refused" when StillHeadless(e) is { } text => (text, Tone.Warn),
            "refused" => (Refused(e, machineName), Tone.Bad),
            _ => ($"{Failed(e, machineName, agentLabel)}{Again(e, machineName)}", Tone.Bad),
        };
    }

    static string BusyText(string? reason)
    {
        if (string.IsNullOrEmpty(reason)) { reason = "the machine is busy with another launch"; }
        var prefix = reason.StartsWith("Busy:", StringComparison.Ordinal) || reason.StartsWith("Held:", StringComparison.Ordinal) ? "" : "Not launched: ";
        var retry = reason.Contains("try again", StringComparison.OrdinalIgnoreCase) ? "" : " Try again in a moment.";
        return $"{prefix}{Sentence(reason)}{retry}";
    }

    // Chief S54 (Dec 18, owner P1): a resume of a session its keeper still holds, in plain words. A host from before says only the code, without the session.
    const string ConsoleRetired = "unsupported:console-retired";
    static string? StillHeadless(Delivery e)
    {
        var r = Result(e);
        if (r?.Code != ConsoleRetired && e.Reason != ConsoleRetired) { return null; }
        // Copilot review (#8484): a host from before sent the code alone for a stale keeper row or an unreadable store too, so it does not say the session runs.
        return r?.Session is not null ? "This session is still running headless. Open it instead." : "Couldn't resume this session. If it's still in the session list, open it from there.";
    }

    // What Try again sends: the launch as it was pressed, which the form may no longer show.
    static string Again(Delivery e, string? machineName)
    {
        if (e.Payload is not LaunchRequest l) { return ""; }
        var where = l.Resume is not null ? "resuming its session" : l.Transfer is not null ? $"bringing its session over into {l.Workspace}" : l.Workspace is { } w ? $"in {w}" : "";
        var how = l.Permissions == LaunchProtocol.AllowAll ? "allow all" : "ask permission";
        return $" Try again sends that same launch to {NameOr(machineName)}: {l.Agent}{(where.Length > 0 ? $" {where}" : "")}, {how}.";
    }

    static string Sentence(string s) => s.Length > 0 && !".!?".Contains(s[^1]) ? $"{s}." : s;
}
