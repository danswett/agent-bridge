using System.Collections.ObjectModel;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// One entry of the machine picker over the cards: every machine, or one of them.
public sealed class MachineChoice : Observable
{
    string label;

    public MachineChoice(string? key, string label, string? shortLabel = null)
    {
        Key = key;
        this.label = label;
        this.shortLabel = shortLabel ?? "";
    }

    // Null for every machine.
    public string? Key { get; }
    // The name in full with the machine's state ("Build server · 3 sessions · View only"): a tab's
    // tooltip and accessible name, and its line under More (#290).
    public string Label { get => label; internal set => Set(ref label, value); }
    // The machine tabs' words (ui.md §6.1): All, or the machine's name.
    public string Short { get => shortLabel; internal set => Set(ref shortLabel, value); }
    string shortLabel = "";
    public override string ToString() => label;
}

// The window's state: the session cards of every machine, in the person's order as on the PWA
// (SessionOrder, #164); usage across machines; settings; and what the connection to this
// machine's host says. One timer moves relative times on and raises toasts when they come due.
public sealed partial class MainViewModel : Observable
{
    readonly Machine local;
    readonly List<Machine> machines = [];
    readonly Dictionary<Machine, Action> unhook = [];
    readonly Dictionary<string, SessionCardViewModel> byId = new(StringComparer.Ordinal);
    readonly Dictionary<SessionCardViewModel, Machine> owner = [];
    readonly HashSet<Machine> baselined = [];
    readonly Dictionary<Machine, string> capabilities = [];
    Fleet? fleet;
    MachineChoice? selected;
    // The sweep (#7700): on screen, once something it draws has changed, at most every five seconds;
    // the roster (while the Fleet page is shown) and Slow on their own times.
    static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(5), RosterEvery = TimeSpan.FromSeconds(15), SlowEvery = TimeSpan.FromSeconds(30);
    long? sweepAt, rosterAt, slowAt;
    // The wall time the sweep last drew at; what changes after it is what the next sweep must draw.
    DateTimeOffset? swept;

    public MainViewModel(HostConnection host, CardContext cards, UsageViewModel usage, SettingsViewModel? settings = null, ToastPlanner? toasts = null, SessionOrder? order = null)
        : this(new Machine(Machine.LocalKey, host, cards, toasts), usage, settings, order) { }

    public MainViewModel(Machine local, UsageViewModel usage, SettingsViewModel? settings = null, SessionOrder? order = null, SessionRecovery? recovery = null)
    {
        this.local = local;
        Recovery = recovery;
        pendingReading = recovery?.Current;
        restoreSelection = recovery is not null;
        Usage = usage;
        Settings = settings;
        if (settings is not null)
        {
            settings.SendHistory.Roster = () => machines.SelectMany(m =>
            {
                var id = Reader(m)?.Id ?? m.Key;
                return new[] { new SendHistoryIdentity(id, "", "", m.Name) }
                    .Concat(m.Host.Sessions.All.Select(s => new SendHistoryIdentity(id,
                        s.Id, !string.IsNullOrWhiteSpace(s.DisplayTitle) ? s.DisplayTitle
                            : string.IsNullOrWhiteSpace(s.Title) ? "Untitled session" : s.Title, m.Name)));
            }).Concat(OfflineMachines.Select(m => new SendHistoryIdentity(m.Id, "", "", m.Name)));
        }
        Order = order ?? new SessionOrder(null);
        Order.Dirtied += Due;
        toldSort = Order.Sort;
        Order.AccountUsed += () => fleet?.ReadSeatsSoon();
        Machines.Add(new MachineChoice(null, "All machines"));
        selected = Machines[0];
        Add(local);
    }

    public ObservableCollection<SessionCardViewModel> Sessions { get; } = [];

    // A row or a Needs you entry being added because a host just added it (ui.md §5.3, Arriving):
    // true only while it is being inserted, so a list's handler for the insert can tell it from
    // an item shown again (the machine picker, a reorder, a list read after connecting).
    public bool IsArriving(object item) => arriving.Contains(item);
    readonly HashSet<object> arriving = [];
    public UsageViewModel Usage { get; }
    public SettingsViewModel? Settings { get; }
    public Machine Local => local;
    public IReadOnlyList<Machine> AllMachines => machines;
    // Every machine's cards, whatever the picker shows.
    public IEnumerable<SessionCardViewModel> AllCards => byId.Values;

    // The picker: every machine, then each one. Shown once there is more than one machine.
    public ObservableCollection<MachineChoice> Machines { get; } = [];
    public bool ShowMachines => machines.Count > 1;
    public MachineChoice? SelectedMachine
    {
        get => selected;
        set
        {
            // A choice no longer listed (its machine forgotten, or kept offline past its time,
            // while a menu still held it) would filter the list to nothing under All's tab.
            if (value is null || !Machines.Contains(value) || !Set(ref selected, value)) { return; }
            // Opened by the person: a host that refused this device is asked again now (#602).
            if (value.Key is { } key && key != Machine.LocalKey) { MachineOf(key)?.Host.RetryNow(); }
            Refilter();
            // The session open stays open only while its row is listed.
            if (open is not null && !Visible(open)) { Selected = null; }
            Raise(nameof(Empty));
            Raise(nameof(EmptyText));
        }
    }

    HostConnection host => local.Host;

    public bool Connected => host.State == LinkState.Connected;
    public bool Empty => Connected && Sessions.Count == 0 && TrailingGroupHeaders.All(h => h.Count == 0);  // folded rows are still sessions
    public string EmptyText => SelectedMachine?.Key is { } key && key != Machine.LocalKey
        ? $"No agent sessions on {MachineOf(key)?.Name ?? "that machine"} right now."
        : machines.Count > 1 && SelectedMachine?.Key is null
            ? "No agent sessions on any of your machines right now. Start Copilot CLI, Claude Code or Codex and it appears here."
            : "No agent sessions on this machine right now. Start Copilot CLI, Claude Code or Codex and it appears here.";
    public string MachineName => host.Hello?.Machine.Name ?? Environment.MachineName;
    // This machine's host's relay device id, once it has said hello: never listed as another machine.
    // Kept while the pipe is down: the relay's list of machines goes on changing meanwhile.
    string? localId;
    public string? LocalMachineId => localId = host.Hello?.Machine.Id ?? host.Status?.Machine.Id ?? localId;

    // A line across the top when something stops the app from doing its job, and only once that
    // has lasted (LastingBanner): its words are kept while it stays up its minimum after the state ends.
    public string? Banner => Stops ?? (bannerRule.Shown ? lastBanner : null);
    string? lastBanner;
    readonly LastingBanner bannerRule = new();
    string? Stops => host.State switch
    {
        LinkState.NotRunning => $"The {Product.HostName} is not running on this machine. Start it from Settings.",
        LinkState.Refused => $"The {Product.HostName} refused this app: {host.StateDetail}",
        LinkState.Connecting => $"Connecting to the {Product.HostName}…",
        _ => ReadOnlyWhy,
    };
    public bool HasBanner => bannerRule.Shown;

    // What an action on a session said after its card had gone (CardContext.Notice): Convert to headless ends the
    // session's console, which removes its card, often before the machine replies. Up until dismissed or replaced.
    public string? Notice { get; private set; }
    public Tone NoticeTone { get; private set; }
    public bool HasNotice => Notice is not null;
    public void ShowNotice(string text, Tone tone)
    {
        (Notice, NoticeTone) = (text, tone);
        Raise(nameof(NoticeTone));
        Raise(nameof(Notice));
        Raise(nameof(HasNotice));
    }
    public void DismissNotice()
    {
        if (Notice is null) { return; }
        Notice = null;
        Raise(nameof(Notice));
        Raise(nameof(HasNotice));
    }

    // Called when the link or the host's status changes, and when the rule is due: a banner's grace
    // and minimum are measured in time, not in changes.
    void SyncBanner()
    {
        var was = bannerRule.Shown;
        if (Stops is { } words) { lastBanner = words; }
        bannerRule.Update(Stops is not null, Time.GetUtcNow());
        Raise(nameof(Banner));
        if (was != bannerRule.Shown) { Raise(nameof(HasBanner)); }
        if (bannerRule.Due is not null) { Due(); }
    }

    // Why answers, replies and End session are off on this machine's cards, when its host says so.
    public string? ReadOnlyWhy => (host.Status?.ReadOnly ?? host.Status?.AgentHaBridge) is { Length: > 0 } why
        ? $"Answering, replying and ending sessions are off: {Words.Sentence(Words.ReadOnlyReason(why))} {Words.ReadOnlyApprovals}"
        : null;

    // The account's machines that are offline (the relay's roster), each with a two-press Forget.
    public ObservableCollection<OfflineMachineViewModel> OfflineMachines { get; } = [];
    public bool ShowOfflineMachines => OfflineMachines.Count > 0;

    // On the UI thread, from the fleet: entries for machines still offline are kept (an arm with
    // them), a machine no longer listed goes, and a new one is added. fresh: the list is another
    // account's (or relay's), so nothing is kept, an arm least of all.
    internal void SetOffline(IReadOnlyList<KnownMachine> known, Func<string, CancellationToken, Task<string?>> forget, TimeProvider time, bool fresh = false)
    {
        if (fresh) { OfflineMachines.Clear(); }
        var now = known.ToDictionary(k => k.Id, StringComparer.Ordinal);
        foreach (var gone in OfflineMachines.Where(o => !now.ContainsKey(o.Id)).ToList()) { OfflineMachines.Remove(gone); }
        for (var i = 0; i < known.Count; i++)
        {
            var at = OfflineMachines.ToList().FindIndex(o => o.Id == known[i].Id);
            if (at < 0) { OfflineMachines.Insert(i, new OfflineMachineViewModel(known[i], forget, time, Due)); continue; }
            OfflineMachines[at].Update(known[i]);
            if (at != i) { OfflineMachines.Move(at, i); }
        }
        Raise(nameof(ShowOfflineMachines));
        SyncMachineRows();
        Due();
    }

    // The account's other machines whose updates can be seen and asked for (#51): those whose
    // host offers update.* (a read-only one offers none), each with Check and Install.
    public ObservableCollection<MachineUpdateViewModel> MachineUpdates { get; } = [];
    public bool ShowMachineUpdates => MachineUpdates.Count > 0;
    // Checks cannot interrupt an Update all machines run's turns (v1-update.md, #6365): Check all waits for it to end.
    public bool CanCheckAll => !UpdatingAll && (MachineUpdates.Any(u => u.CanCheck) || CheckLocal is not null);
    // This machine's own check, for Check all: its updater's, which Settings shows. Set by the app.
    public Action? CheckLocal
    {
        get => checkLocal;
        set
        {
            checkLocal = value;
            Raise(nameof(CanCheckAll));
            SyncMachineRows();
        }
    }
    Action? checkLocal;
    public TimeProvider Time { get; init; } = TimeProvider.System;

    // This machine's own update once downloaded: the banner over every page, with Restart to
    // update (#516). Set by the app for an installed copy; none for the demo or a build folder.
    public AppUpdateViewModel AppUpdate
    {
        get => appUpdate;
        set { appUpdate = value; Raise(); }
    }
    AppUpdateViewModel appUpdate = new();

    // Check all: every machine listed, and this one.
    public void CheckAll()
    {
        if (UpdatingAll) { return; }
        CheckLocal?.Invoke();
        foreach (var u in MachineUpdates.Where(u => u.CanCheck).ToList()) { u.Check(); }
    }

    void SyncUpdate(Machine m)
    {
        var row = MachineUpdates.FirstOrDefault(u => u.Key == m.Key);
        var shown = !m.IsLocal && !m.Offline && machines.Contains(m) && m.Host.State == LinkState.Connected && m.Host.Can(UpdateProtocol.Capability) && m.Host.Update is not null;
        if (updateNote?.Key == m.Key && (shown || !machines.Contains(m))) { SetUpdateNote(null); }
        if (!shown)
        {
            if (row is null) { return; }
            row.Retire();
            MachineUpdates.Remove(row);
        }
        else if (row is null)
        {
            MachineUpdates.Add(new MachineUpdateViewModel(m, Time)
            {
                SignNow = (choice, request) => fleet?.SignUpdateNow(m.Host.PeerKey, m.Key, choice.Release,
                    choice.Accept, request, choice.Unchecked),
            });
        }
        else { row.Changed(); }
        Raise(nameof(ShowMachineUpdates));
        Raise(nameof(CanCheckAll));
        SyncMachineRows();
    }

    // What the Sessions page says about the account's other machines, when there is something.
    (string Key, string Text)? updateNote;
    public string? FleetNote => updateNote is { } note ? $"{fleet?.Note} {note.Text}".Trim() : fleet?.Note;
    public string? UpdateAnnouncement => updateNote?.Text;
    public bool HasFleetNote => FleetNote is not null;
    void SetUpdateNote((string Key, string Text)? value)
    {
        updateNote = value;
        Raise(nameof(FleetNote)); Raise(nameof(HasFleetNote)); Raise(nameof(UpdateAnnouncement));
    }
    public async Task InstallMachineUpdateNowAsync(MachineUpdateViewModel update, Func<MachineUpdateNowPrompt, Task<bool>> confirm)
    {
        await update.InstallNowAsync(confirm);
        if (!MachineRows.Any(r => r.Update == update && r.Status != "Offline") && machines.Any(m => m.Key == update.Key) && update.Note is { } note) { SetUpdateNote((update.Key, $"{update.Name}: {note}")); }
    }

    // Raised on the UI thread when a machine comes or goes, or what one offers may have changed.
    public event Action? MachinesUpdated;

    // Raised on the UI thread when this machine's host says hello or goes.
    public event Action? LocalChanged;
    // Another machine gone, by its key, after its cards and toasts.
    public event Action<string>? MachineRemoved;

    internal Fleet? Fleet => fleet;

    // A manage.agents.set press for another machine (AgentSwitchesModel), signed for the key its channel proved; null without a fleet.
    public AgentBridge.Protocol.SignedCommand? SignAgents(byte[]? machinePublic, string machine, System.Text.Json.JsonElement args, string request) =>
        fleet?.SignAgents(machinePublic, machine, args, request);

    internal void AttachFleet(Fleet f)
    {
        fleet = f;
        SetUpdateNote(null);
        void Note()
        {
            Raise(nameof(FleetNote));
            Raise(nameof(HasFleetNote));
        }
        f.Changed += Note;
        Settings?.AttachFleet(f);
        // Now too: a link that starts signed out has no change to announce, and the note it
        // has would otherwise wait for an unrelated update.
        Note();
    }

    // What holds each machine's discovery shows on its Machines row once the hold has lasted two
    // minutes (#1064); there is no banner. The row is drawn again when the hold starts or ends.
    public Machine? MachineOf(string? key) => machines.FirstOrDefault(m => m.Key == (key ?? Machine.LocalKey));

    // The name shown for a machine by its relay device id, or by a start of it of at least 8 characters that only one
    // machine's id has (an agent's message label cuts the id short); null for one this app does not list.
    // Each machine's device id and name, as cards last drew agents' messages with them.
    string? machineNames;

    public string? MachineNameOf(string id)
    {
        if (id.Length < 8) { return null; }
        var named = machines.Select(m => (Id: m.IsLocal ? LocalMachineId : m.Key, m.Name))
            .Where(m => m.Id is { } i && i.StartsWith(id, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(m.Name)).Take(2).ToList();
        return named.Count == 1 ? named[0].Name : null;
    }

    // Adds a machine and its cards; on the UI thread.
    public void Add(Machine m)
    {
        if (machines.Contains(m)) { return; }
        machines.Add(m);
        m.Cards.Notice = ShowNotice;
        m.Cards.TimesMoved = Due;
        var sessions = m.Host.Sessions;
        Action<Session> upsert = s => OnUpsert(m, s);
        Action<string> removed = id => OnRemoved(m, id);
        Action synced = () => Synced(m);
        Action changed = () => OnHostChanged(m);
        // A snapshot begun or done changes whether this machine's sign-ins can be shown (#800), which
        // its currency alone doesn't say for this machine.
        Action begun = () => { Restale(m); SyncNeedsYou(); SyncSignIns(); };
        Action<string, System.Text.Json.JsonElement> signIn = (ev, data) => OnAgentSignIn(m.Key, ev, data);
        sessions.Upserted += upsert;
        sessions.Removed += removed;
        sessions.Synced += synced;
        sessions.SnapshotBegun += begun;
        // Its Machines row says "Discovery held" once the hold has lasted two minutes (#1064).
        sessions.HeldChanged += SyncMachineRows;
        m.Host.Changed += changed;
        m.Host.AgentSignIn += signIn;
        // After the machine's own handler (Machine, made before it is added) has unconfirmed its rows.
        m.Host.Gapped += begun;
        unhook[m] = () =>
        {
            sessions.Upserted -= upsert;
            sessions.Removed -= removed;
            sessions.Synced -= synced;
            sessions.SnapshotBegun -= begun;
            sessions.HeldChanged -= SyncMachineRows;
            m.Host.Changed -= changed;
            m.Host.AgentSignIn -= signIn;
            m.Host.Gapped -= begun;
        };
        Machines.Add(new MachineChoice(m.Key, m.Name));
        currency[m] = CurrencyOf(m);
        foreach (var s in sessions.All) { OnUpsert(m, s); }
        MachinesChanged();
        OnHostChanged(m);
    }

    // Each machine's rows as last drawn: whether they can be acted on, and whether it is away
    // (offline, or its link down) and so says so.
    readonly Dictionary<Machine, (bool Current, bool Offline, bool Connected, bool SnapshotCurrent)> currency = [];

    static (bool Current, bool Offline, bool Connected, bool SnapshotCurrent) CurrencyOf(Machine m) => (m.Current, m.Offline, m.Host.State == LinkState.Connected, m.SnapshotCurrent);

    // A machine left the relay's presence or came back (Fleet), its link went or came, or a snapshot
    // began or confirmed its rows (#269): its cards say whether they can be acted on, Needs you and
    // the badges count only questions that can be answered, and its toasts wait while it is away.
    internal void Restale(Machine m)
    {
        if (!machines.Contains(m)) { return; }
        var now = CurrencyOf(m);
        if (currency.TryGetValue(m, out var was) && was == now) { return; }
        currency[m] = now;
        if (!now.Current && (now.Offline || !now.Connected)) { m.Toasts?.Away(); }
        // Its toasts held while it was away may be due now; and the sweep, for its rows (#7700).
        Due();
        foreach (var (c, _) in owner.Where(p => p.Value == m)) { c.CurrentChanged(); }
        SyncNeedsYou();
        RefreshLabels();
        if (needsYouFilter && now.Current && !was.Current) { Rearrange(); }
        MachinesUpdated?.Invoke();
    }

    // The relay's presence renamed a machine (#7700): shown at once wherever it names one whose host has not said hello.
    internal void Renamed(Machine m)
    {
        if (!machines.Contains(m)) { return; }
        RefreshLabels();
        MachinesUpdated?.Invoke();
    }

    // A machine the fleet no longer lists (forgotten, another account's, none to find it through, or
    // offline past Fleet.OfflineKeep): its cards and toasts go with it. One only offline for now is
    // kept, its rows marked (Restale).
    public void Remove(string key)
    {
        if (MachineOf(key) is not { IsLocal: false } m) { return; }
        foreach (var (id, card) in byId.Where(p => owner[p.Value] == m).ToList())
        {
            Deselect(card);
            byId.Remove(id);
            owner.Remove(card);
            keys.Remove(card);
            card.Detach();
            Sessions.Remove(card);
        }
        Rearrange();
        m.Toasts?.MachineGone();
        MachineRemoved?.Invoke(key);
        // A launch's open stays: the machine may be back in a moment, with the session it started.
        pendingOpens.RemoveWhere(p => p.Machine == key);
        focusOpens.RemoveWhere(p => p.Machine == key);
        unhook.Remove(m, out var undo);
        undo?.Invoke();
        machines.Remove(m);
        SyncUpdate(m);
        baselined.Remove(m);
        capabilities.Remove(m);
        currency.Remove(m);
        if (Machines.FirstOrDefault(c => c.Key == key) is { } choice)
        {
            if (SelectedMachine == choice) { SelectedMachine = Machines[0]; }
            Machines.Remove(choice);
        }
        MachinesChanged();
        SyncNeedsYou();
        Raise(nameof(Empty));
        UpdateUsage();
    }

    void MachinesChanged()
    {
        MachinesUpdated?.Invoke();
        Raise(nameof(ShowMachines));
        Raise(nameof(EmptyText));
        RefreshLabels();
        // Cards say which machine they are on once there is more than one, and so does the lane.
        foreach (var c in byId.Values) { c.CapabilitiesChanged(); }
        SyncNeedsYou();
    }

    void RefreshLabels()
    {
        var names = string.Join('\n', machines.Select(m => $"{(m.IsLocal ? LocalMachineId : m.Key)}\t{m.Name}"));
        if (names != machineNames)
        {
            machineNames = names;
            foreach (var c in byId.Values) { c.MachineNamesChanged(); }
        }
        foreach (var choice in Machines)
        {
            if (choice.Key is null) { choice.Label = "All machines"; choice.Short = "All"; continue; }
            if (MachineOf(choice.Key) is not { } m) { continue; }
            choice.Short = m.Name;
            var count = byId.Values.Count(c => owner[c] == m);
            var state = m.Offline ? "offline" : m.Host.State == LinkState.Connected ? Words.Plural(count, "session", "sessions") : "connecting…";
            // As its row on Machines says it (§6.6): the tab is the only place the list names it.
            var viewOnly = !m.Offline && ViewOnlyWhy(m) is not null ? " · View only" : "";
            choice.Label = $"{m.Name}{(m.IsLocal ? " (this machine)" : "")} · {state}{viewOnly}";
        }
        SyncMachineRows();
    }

    // A toast or the tray asked for this session: the window shows it.
    public event Action<SessionCardViewModel>? OpenRequested;

    // A toast clicked with the app closed starts it before the host has sent its sessions; the
    // session asked for opens when it arrives.
    // Sessions asked to open before their cards arrived: several, since launches on two machines
    // can both start before either card comes. A toast's is dropped when the machine's next list
    // lacks it (the session ended); a launch's waits for its session to register, which can come
    // after such a list (a folder-trust question answered at the machine).
    readonly HashSet<(string Machine, string Session)> pendingOpens = [];
    readonly HashSet<(string Machine, string Session)> launchOpens = [];
    // Of those, the ones whose session takes keyboard focus once it opens (a toast's).
    readonly HashSet<(string Machine, string Session)> focusOpens = [];

    public void Open(string? sessionId) => Open(null, sessionId);

    // focus: keyboard focus goes with it (SessionCardViewModel.WantsFocus), as Needs you's does: on
    // its question's heading, never one of its answers (#484), so the next Tab is in the session.
    public void Open(string? machineKey, string? sessionId, bool untilItArrives = false, bool focus = false)
    {
        if (sessionId is null) { return; }
        var wanted = (machineKey ?? Machine.LocalKey, sessionId);
        if (!byId.TryGetValue(CardKey(wanted.Item1, sessionId), out var card))
        {
            (untilItArrives ? launchOpens : pendingOpens).Add(wanted);
            if (focus) { focusOpens.Add(wanted); }
            return;
        }
        pendingOpens.Remove(wanted);
        launchOpens.Remove(wanted);
        focus |= focusOpens.Remove(wanted);
        // A card the picker hides is shown: it is what was asked for.
        if (!Visible(card)) { SelectedMachine = Machines[0]; }
        // Unfolded too, as before the panes: the fold store still keeps it, and Needs you's tests
        // (#165) hold opening to it.
        card.Folded = false;
        Selected = card;
        if (focus) { card.WantsFocus = true; }
        OpenRequested?.Invoke(card);
    }

    static string CardKey(string machine, string session) => $"{machine}\n{session}";

    void OnHostChanged(Machine m)
    {
        if (m == local) { LocalChanged?.Invoke(); }
        UpdateUsage();
        var caps = string.Join(",", m.Host.Capabilities);
        if (!capabilities.TryGetValue(m, out var before) || caps != before)
        {
            capabilities[m] = caps;
            foreach (var (c, _) in owner.Where(p => p.Value == m)) { c.CapabilitiesChanged(); }
            SyncNeedsYou();
        }
        if (m.Host.State != LinkState.Connected) { baselined.Remove(m); }
        Restale(m);
        SyncUpdate(m);
        MachinesUpdated?.Invoke();
        RefreshLabels();
        Raise(nameof(Connected));
        Raise(nameof(Empty));
        Raise(nameof(EmptyText));
        SyncBanner();
        Raise(nameof(ReadOnlyWhy));
        Raise(nameof(MachineName));
        Raise(nameof(FleetNote));
        Raise(nameof(HasFleetNote));
        // Its sign-ins needed (#800) come as a change to the host.
        SyncSignIns();
    }

    // Each machine's readings marked with the machine that took them, merged, and kept between runs
    // for the account this machine's host is signed in to (#172). Another machine's only while it
    // was listed for that account: this machine's host can say it is signed in to another before
    // the fleet has followed it, and the first account's readings would be kept as the next's.
    // Every machine's entries go to the cache as they are, not combined here: it leaves out readings
    // past their 14 days and forgotten machines' first, so neither can win over one that stands.
    void UpdateUsage()
    {
        var account = host.Status is { } status ? status.Account?.AccountId ?? "" : null;
        // This machine's host passes on other machines' readings for its account; when it names
        // another, the report it sent before still holds the last account's until it sends the next
        // (paced, so up to 15 s later). Its own readings stand meanwhile; those it passed on wait.
        if (account is { Length: > 0 })
        {
            if (usageAccount is not null && usageAccount != account) { heldOver = host.Usage; }
            usageAccount = account;
        }
        if (heldOver is not null && !ReferenceEquals(heldOver, host.Usage)) { heldOver = null; }
        Usage.Present(machines.Select(m => m.Host.Hello?.Machine.Id).OfType<string>());
        Usage.Update(
            new UsageReport([.. machines
                .Where(m => m.IsLocal || account is not { Length: > 0 } || m.ListedFor is null || m.ListedFor == account)
                .SelectMany(m => UsageMerge.ReadOn(
                    m.IsLocal && heldOver is not null ? new UsageReport([.. m.Host.Usage.Agents.Where(a => a.ReadBy is null)]) : m.Host.Usage,
                    Reader(m)).Agents.Where(a => a.ReadBy is not null))]),
            LocalMachineId,
            account,
            roster is { } r && account is { Length: > 0 } && (r.From is null || r.From == account) ? r.Members : null);
    }

    // Which machine a machine's own readings were taken by. Its hello says, while connected; a
    // channel that has dropped clears that but keeps the last report, which is still that machine's:
    // its relay device id (or, for this one, its own), so a reading kept is never left unattributed,
    // unshown as "read on" and beyond a forget. None known: its own readings are left out.
    MachineInfo? Reader(Machine m) => m.Host.Hello?.Machine
        ?? ((m.IsLocal ? LocalMachineId : m.Key) is { } id ? new MachineInfo(id, m.Name, "", "") : null);

    // The account usage was last kept for, and this machine's host's report from before it named
    // the one it is on now (UpdateUsage).
    string? usageAccount;
    UsageReport? heldOver;
    // The account's machines as the relay's roster last had them, online or not, and the account
    // that roster is of (null: a link that does not say).
    (IReadOnlySet<string> Members, string? From)? roster;

    // On the UI thread, from the fleet, whenever it lists the account's machines: what was read by
    // any machine not in a relay's roster was read by one forgotten, perhaps while this app was
    // closed, and is shown and kept no more (#50, #172). members: null while there is no current
    // roster, which then holds nothing back.
    internal void Roster(IEnumerable<string>? members, string? from)
    {
        if (members is null)
        {
            if (roster is null) { return; }
            roster = null;
            UpdateUsage();
            return;
        }
        var next = new HashSet<string>(members, StringComparer.Ordinal);
        if (LocalMachineId is { } me) { next.Add(me); }
        if (roster is { } r && r.From == from && r.Members.SetEquals(next)) { return; }
        roster = (next, from);
        UpdateUsage();
    }

    // On the UI thread, from the fleet: a machine forgotten from the account's roster, from this
    // device or another, takes its usage readings with it (#50, #172).
    internal void Forgotten(string machineId) => Usage.Forget(machineId);

    // A reply's turn settled with this update and waits to be reported (TurnClock, #7700).
    public event Action? TurnsSettled;

    void OnUpsert(Machine m, Session s)
    {
        Order.Observe(m.Key, s, snapshot: !m.Host.Sessions.Complete);
        var key = CardKey(m.Key, s.Id);
        // A session a host adds once its machine's list has been read is news, and fades in where
        // it lands; those of a list being read (after connecting, or again after a gap in the
        // events, on the same connection) are what was there all along.
        var live = Live(m);
        var known = byId.TryGetValue(key, out var card);
        // Only this upsert's own question is news to Needs you, wherever its entry is built (the
        // card's update brings the lane up to date as its question model changes): entries built
        // as a list is read, or as a machine's rows are confirmed again, are not.
        askedNow = live && s.Question is { } q && (!known || card!.Session.Question?.Id != q.Id) ? key : null;
        try
        {
            var fresh = false;
            var was = card?.Session;
            if (known) { card!.Update(s); }
            else
            {
                card = new SessionCardViewModel(s, m.Cards);
                byId[key] = card;
                owner[card] = m;
                keys[card] = key;
                Hook(card);
                RefreshLabels();
                fresh = live;
                // A session new here may have taken a role's seat from the one before it.
                if (m.Host.Sessions.Complete) { fleet?.ReadSeatsSoon(); }
            }
            if (known) { if (!Unmoved(m, card!, was!)) { RearrangeSoon(); } }
            else
            {
                if (fresh) { arriving.Add(card); }
                try { Rearrange(); }
                finally { arriving.Remove(card); }
            }
            if (m.Toasts is { } toasts)
            {
                // The first list after connecting is a baseline, not news.
                if (!baselined.Contains(m)) { toasts.Baseline([s]); }
                else { toasts.Upsert(s); }
            }
            SyncNeedsYou();
            // Its toast, or a text the sweep draws, may now be due sooner (#7700).
            Due();
        }
        finally { askedNow = null; }
        if (card.Reply?.Turns.Pending == true) { TurnsSettled?.Invoke(); }
        Raise(nameof(Empty));
        if (pendingOpens.Contains((m.Key, s.Id)) || launchOpens.Contains((m.Key, s.Id))) { Open(m.Key, s.Id); }
        if (m.Host.Sessions.Complete) { RestoreSelection(m); }
    }

    void OnRemoved(Machine m, string id)
    {
        if (!byId.Remove(CardKey(m.Key, id), out var card)) { return; }
        Deselect(card);
        owner.Remove(card);
        keys.Remove(card);
        card.Detach();
        Sessions.Remove(card);
        Order.Ended(m.Key, card.Session);
        Rearrange();
        fleet?.ReadSeatsSoon();
        m.Toasts?.Remove(id);
        // A sign-in group's count changed: its toast is due now, not at the old timer.
        Due();
        RefreshLabels();
        SyncNeedsYou();
        Raise(nameof(Empty));
    }

    // A machine whose whole list has been read on this connection, and is not being read again: its
    // upserts are live, and what they add is news (ui.md §5.3, Arriving).
    bool Live(Machine m) => baselined.Contains(m) && m.Host.Sessions.Complete;

    // The session whose upsert asked its question just now, while Needs you is brought up to date.
    string? askedNow;

    // Once the snapshot after connecting has been read, later upserts are news to toast.
    public void Synced() => Synced(local);

    void Synced(Machine m)
    {
        baselined.Add(m);
        m.Cards.Folds.Keep(owner.Where(p => p.Value == m).Select(p => p.Key.Id));
        // The session a toast asked for has ended since.
        pendingOpens.RemoveWhere(p => p.Machine == m.Key && !byId.ContainsKey(CardKey(p.Machine, p.Session)));
        focusOpens.RemoveWhere(p => p.Machine == m.Key && !byId.ContainsKey(CardKey(p.Machine, p.Session)) && !launchOpens.Contains(p));
        Order.Synced(m.Key, owner.Where(p => p.Value == m).Select(p => p.Key.Id).ToHashSet(StringComparer.Ordinal));
        Rearrange();
        fleet?.ReadSeatsSoon();
        RestoreSelection(m);
        RefreshLabels();
        Restale(m);
        SyncNeedsYou();
        SyncSignIns();
    }

    bool Shows(Machine m) => SelectedMachine?.Key is not { } key || key == m.Key;

    bool Visible(SessionCardViewModel card) => owner.TryGetValue(card, out var m) && Shows(m);

    // The picker changed: the cards it shows, in order.
    void Refilter()
    {
        Rearrange();
    }

    // The window is shown and not minimized (#7700). Off screen nothing it draws needs the clock,
    // so Tick raises only toasts, and NextDue says when one is due; back on screen everything the
    // clock moved is drawn at once, before the next tick.
    public bool OnScreen
    {
        get => onScreen;
        set
        {
            if (onScreen == value) { return; }
            onScreen = value;
            // The timer is re-armed even if catching up throws: idle off screen it was stopped, and on
            // screen nothing else would start it again.
            try
            {
                if (value) { CatchUp(); }
                else { Order.Flush(); }
            }
            finally { DueChanged?.Invoke(); }
        }
    }

    bool onScreen = true;

    // NextDue may have moved earlier: the app re-arms its timer.
    public event Action? DueChanged;

    // How long until Tick next has work, or null when nothing is pending at all. Off screen, the next
    // toast. On screen also each job's own due time (#7700): the five-second sweep, a batch of Most
    // recent's, the banner's grace or minimum, an offline machine's arm or "last seen"; and a second
    // while a machine restarts or a sign-in is held. No ceiling wakes it meanwhile: back from sleep
    // and on a wall-clock change the app re-arms the timer, and one that fires early finds nothing and re-arms.
    public TimeSpan? NextDue
    {
        get
        {
            var now = Time.GetUtcNow();
            DateTimeOffset? next = null;
            void Sooner(DateTimeOffset? at) { if (at is { } a && (next is not { } n || a < n)) { next = a; } }
            foreach (var m in machines) { Sooner(m.Toasts?.NextDue()); }
            if (onScreen)
            {
                Sooner(recentDue);
                Sooner(bannerRule.Due);
                foreach (var o in OfflineMachines) { Sooner(o.NextDue()); }
                foreach (var h in HeldDue(now)) { Sooner(h); }
                foreach (var s in SignInDue(now)) { Sooner(s); }
                if (EverySecond) { Sooner(now + TimeSpan.FromSeconds(1)); }
                var stamp = Time.GetTimestamp();
                // Never sooner than five seconds after the last: no text is staler than that, as before.
                if (DrawnChange() is { } change) { var floor = now + Time.GetElapsedTime(stamp, SweepAt); Sooner(change > floor ? change : floor); }
                Sooner(now + Time.GetElapsedTime(stamp, SlowAt));
                if (fleetShown) { Sooner(now + Time.GetElapsedTime(stamp, RosterAt)); }
            }
            if (next is not { } due) { return null; }
            var wait = due - now;
            return wait <= TimeSpan.Zero ? TimeSpan.Zero : wait;
        }
    }

    // What is drawn on its second: a restarting machine's row, a signed-in hold's end (#902).
    bool EverySecond => restarting.Count > 0 || signInFlows.Values.Any(f => f.Held);

    // The sweep's next due time, on the monotonic clock: a wall-clock change does not move it.
    long SweepAt => sweepAt ??= Time.GetTimestamp() + Stamp(SweepEvery);
    long SlowAt => slowAt ??= Time.GetTimestamp() + Stamp(SlowEvery);
    long RosterAt => rosterAt ??= Time.GetTimestamp() + Stamp(RosterEvery);

    // When the sweep next draws something different (#7700), null when nothing it draws moves with the
    // clock: each card's ages, the ended rows' "ended 3m ago", and now for Needs you's seconds or an
    // order to write.
    DateTimeOffset? SweepChange(DateTimeOffset now)
    {
        if (NeedsYou.Count > 0 || Order.Dirty) { return now; }
        DateTimeOffset? next = null;
        void Sooner(DateTimeOffset? at) { if (at is { } a && (next is not { } n || a < n)) { next = a; } }
        foreach (var c in byId.Values) { Sooner(c.NextTimeChange(now)); }
        if (!needsYouFilter) { foreach (var e in Order.EndedTimes) { Sooner(Words.NextChange(e, now)); } }
        // An offline machine's row says when it was last seen, cards or none (MachineRows).
        foreach (var m in machines) { if (m.OfflineSince is { } since) { Sooner(Words.NextChange(since, now)); } }
        return next;
    }
    DateTimeOffset? DrawnChange() => swept is { } s ? SweepChange(s) : Time.GetUtcNow();
    long Stamp(TimeSpan t) => (long)(t.TotalSeconds * Time.TimestampFrequency);

    void Due() => DueChanged?.Invoke();

    // On the UI thread when NextDue is up. Each job runs only once due; what has nothing to do is cheap.
    public void Tick()
    {
        if (!onScreen)
        {
            foreach (var m in machines) { m.Toasts?.Tick(); }
            return;
        }
        ReleaseRecent();
        foreach (var m in machines) { m.Toasts?.Tick(); }
        foreach (var o in OfflineMachines) { o.Tick(); }
        SyncBanner();
        if (restarting.Count > 0 || HeldUndrawn(Time.GetUtcNow())) { SyncMachineRows(); }
        var now = Time.GetTimestamp();
        // The Fleet page reads the roster while it is shown (F2, #7651).
        if (fleetShown && Time.GetElapsedTime(now, RosterAt) <= TimeSpan.Zero) { rosterAt = now + Stamp(RosterEvery); _ = ReadRosterAsync(); }
        if (Time.GetElapsedTime(now, SlowAt) <= TimeSpan.Zero) { slowAt = now + Stamp(SlowEvery); Slow(); }
        if (Time.GetElapsedTime(now, SweepAt) > TimeSpan.Zero || DrawnChange() is not { } change || change > Time.GetUtcNow())
        {
            // A signed-in hold ends on its second, and a code runs out on its own, not at the next sweep (#902).
            if (signInFlows.Values.Any(f => f.Held) || SignInOverdue(Time.GetUtcNow())) { SyncSignIns(); }
            return;
        }
        sweepAt = now + Stamp(SweepEvery);
        Sweep();
    }

    // Back on screen: every tick's work at once, so nothing drawn is older than it would have been.
    void CatchUp()
    {
        sweepAt = Time.GetTimestamp() + Stamp(SweepEvery);
        slowAt = Time.GetTimestamp() + Stamp(SlowEvery);
        rosterAt = Time.GetTimestamp() + Stamp(RosterEvery);
        ReleaseRecent();
        foreach (var m in machines) { m.Toasts?.Tick(); }
        foreach (var o in OfflineMachines) { o.Tick(); }
        SyncBanner();
        SyncMachineRows();
        if (fleetShown) { _ = ReadRosterAsync(); }
        Sweep();
        Slow();
    }

    void Sweep()
    {
        swept = Time.GetUtcNow();
        foreach (var c in byId.Values) { c.RefreshTimes(); }
        RefreshEnded();
        RefreshNeedsYou();
        // A code runs out, and "signed in" goes, with nothing from the machine (#800).
        SyncSignIns();
        // A machine kept offline says when it was last seen, which moves on; a hold waiting for
        // its two minutes is drawn when they are up (#1064).
        if (machines.Any(m => m.Offline) || machines.Any(m => m.Host.Sessions.Held is not null)) { SyncMachineRows(); }
        Order.Flush();
        // A flush that failed turned the list to Most recent: arrange it so, and tell the picker.
        if (Order.Sort != toldSort) { Rearrange(); }
    }

    void Slow()
    {
        Usage.Refresh();
        foreach (var u in MachineUpdates) { u.Changed(); }
    }
}
