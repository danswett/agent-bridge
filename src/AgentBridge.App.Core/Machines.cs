using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// One machine the app shows: this one, over the local pipe, or another of the account's,
// over a channel through the relay. Everything a card does goes to its own machine's host.
public sealed class Machine : IAsyncDisposable
{
    public const string LocalKey = "local";

    public Machine(string key, HostConnection host, CardContext cards, ToastPlanner? toasts = null)
    {
        Key = key;
        Host = host;
        Cards = cards;
        Toasts = toasts;
        cards.EnrollmentOrigin = IsLocal ? EnrollmentOrigin.Local : EnrollmentOrigin.Remote;
        cards.SnapshotCurrent = () => SnapshotCurrent;
        // Nor are rows a gap in its events may have left out of date (#427): the recovery's snapshot
        // begins only once it has read hello, status and usage again, and until then the list looked
        // whole, so answers, replies, End session and toasts' buttons went on against it. This
        // machine's too, for its sign-ins only (Confirmed): Current still counts its rows as its
        // host's word, so its questions are as before.
        host.Gapped += Unconfirm;
        if (IsLocal) { return; }
        // Another machine's rows are acted on only while they are its host's word now (#269): its
        // cards, its toasts and its deliveries all ask, so a press, a toast's button or Needs you
        // can't answer a question kept from before it went.
        cards.Current = () => Current;
        cards.Away = Away;
        cards.Deliveries.Hold = Hold;
        if (toasts is not null) { toasts.Held = () => !Current; }
        // Before MainViewModel hears of the change (it subscribes after): a dropped link's rows are
        // the host's again only from a snapshot begun after it dropped.
        var up = false;
        host.Changed += () =>
        {
            var now = host.State == LinkState.Connected;
            if (up && !now) { Unconfirm(); }
            up = now;
        };
    }

    // "local" for this machine; another machine's relay device id.
    public string Key { get; }
    public bool IsLocal => Key == LocalKey;
    public HostConnection Host { get; }
    internal UpdateNowPresses NowPresses { get; } = new();
    public CardContext Cards { get; }
    public Deliveries Deliveries => Cards.Deliveries;
    public ToastPlanner? Toasts { get; }
    // What the relay's presence calls it, until its host says hello.
    public string? PresenceName { get; set; }
    // The account (its id) the fleet listed it for, when known: its usage is that account's only
    // (#172). Null for this machine, and for a machine from a link that does not say.
    public string? ListedFor { get; set; }

    public string Name => Host.Hello?.Machine.Name ?? PresenceName ?? (IsLocal ? Environment.MachineName : "Another machine");

    // When its host left the relay's presence while the app's relay link stayed up on the same
    // account (#269): the machine stays, its rows marked offline, until it is back, is forgotten,
    // or has been gone Fleet.OfflineKeep. Null while it is online.
    public DateTimeOffset? OfflineSince { get; private set; }
    public bool Offline => OfflineSince is not null;

    // The first snapshot that can confirm its rows: one begun after it was last away, or after the
    // last gap in its events.
    long confirmFrom;

    internal void GoOffline(DateTimeOffset at)
    {
        OfflineSince ??= at;
        Unconfirm();
    }

    // Back in the relay's presence. A channel can outlive a short absence (ChannelHub spares one
    // younger than its presence grace), and then nothing would ever send the snapshot its rows wait
    // for: it is asked for, unless one has begun since.
    internal void BackOnline()
    {
        if (OfflineSince is null) { return; }
        OfflineSince = null;
        // A host that refused this device may have been changed while it was away (#602).
        Host.RetryNow();
        if (Host.Sessions.Snapshots < confirmFrom) { Host.Resync(); }
    }

    void Unconfirm() => confirmFrom = Host.Sessions.Snapshots + 1;

    // No snapshot owed: none since it was last away or its events last had a gap, or one has begun
    // since. This machine too, which Current always counts as its host's word (#800's sign-ins).
    internal bool Confirmed => Host.Sessions.Snapshots >= confirmFrom;
    internal bool SnapshotCurrent => Confirmed && Host.Sessions.Complete;

    // Whether its rows are its host's word now, and so can be acted on: this machine's always (an
    // answer there waits for the host over the pipe, as before #269); another's only while it is in
    // the relay's presence and connected, and a snapshot begun since it was last away (or since a
    // gap in its events) has completed.
    // Never on the copy kept while it was gone: a question that ended meanwhile is not answerable.
    public bool Current => IsLocal || (OfflineSince is null && Host.State == LinkState.Connected && Host.Sessions.Complete && Host.Sessions.Snapshots >= confirmFrom);

    // What its rows say while it is away (ui.md §2.2): offline with when it was last seen, or
    // reconnecting while it is listed but its link is down. Null while connected, even before the
    // snapshot confirms the rows: that is a moment, not news.
    public StatusLine? Away(DateTimeOffset now) => IsLocal ? null
        : OfflineSince is { } since ? StatusRules.Offline(since, now)
        : Host.State != LinkState.Connected ? StatusRules.Reconnecting() : null;

    // What its deliveries may not send now (Deliveries.Hold). An op on a session (an answer, a
    // reply, End session) only while its rows are current; anything else (a launch, a folder-trust
    // answer, which act on no row) only while it is online.
    string? Hold(string op) =>
        op is Ops.SessionAnswer or Ops.SessionReply or Ops.SessionStop ? Current ? null : $"{Name} is not connected now, or has not yet said which of its sessions are still there"
        : Offline ? $"{Name} is offline" : null;

    public ValueTask DisposeAsync() => IsLocal ? ValueTask.CompletedTask : Host.DisposeAsync();
}

// Elsewhere: this app is open in another of the person's Windows sessions, which holds the
// relay link (the same device key can be connected once).
public enum FleetState { Off, SignedOut, Connecting, Connected, Refused, Elsewhere }

// A host the relay says is online for the account.
public sealed record FleetHost(string Id, string Name);

// The app's way to the account's other machines: the relay's presence, and a channel to any
// host in it. The relay in the app; a stand-in in tests and the demo.
public interface IFleetLink : IAsyncDisposable
{
    FleetState State { get; }
    string? Detail { get; }
    IReadOnlyList<FleetHost> Hosts { get; }
    // Changes when the account (or relay) the machines come from does: whatever was shown for
    // the one before goes, even while the new one is still connecting.
    int Account => 0;
    // The account (its id) the hosts listed now come from, while connected; null when not known (a
    // stand-in), which ties them to no account.
    string? AccountId => null;
    // Raised on any thread when the state or the hosts change.
    event Action? Changed;
    void Start();
    // Throws HostNotRunningException when the host cannot be reached now; the caller retries.
    Task<IClientChannel> OpenAsync(string hostId, CancellationToken ct);
    // The relay's blob store, for a reply's files over 256 KiB to these machines; none in a stand-in.
    IBlobStore? Blobs => null;
    // Session transfer (Transfers): what the account's machines other than target hand on, and a
    // command this app signs for one of them. None in a stand-in.
    // Not fresh, a link may answer from what each machine said before (#7697).
    Task<IReadOnlyList<TransferSource>> TransferSourcesAsync(string target, CancellationToken ct, bool fresh = true) => Task.FromResult<IReadOnlyList<TransferSource>>([]);
    SignedCommand? SignTransfer(TransferSource from, string session, string to) => null;
    // The account's machines that are offline, as the relay's roster remembers them; null while
    // the relay keeps none (an older relay), so none can be forgotten either.
    IReadOnlyList<KnownMachine>? Offline => null;
    // Hosts and Offline as one reading of the relay: read apart, a machine coming online in between
    // would be in neither, and look forgotten.
    (IReadOnlyList<FleetHost> Hosts, IReadOnlyList<KnownMachine>? Offline) Snapshot => (Hosts, Offline);
    // Asks the relay to forget one of them: null when it has, or why not (OfflineMachineViewModel.Explain).
    Task<string?> ForgetAsync(string machineId, CancellationToken ct) => Task.FromResult<string?>("unsupported");
    // The account's role seats (seat-read's seats, RoleSeats.HoldersFrom); null from a relay that keeps none, or none at all.
    Task<JsonElement?> SeatsAsync(CancellationToken ct) => Task.FromResult<JsonElement?>(null);

    // A folder-trust answer (launch.trust.answer), signed by this app as a person's device for the
    // machine asking (machinePublic, whose device id is machine), for exactly that question, choice
    // and request. Null when it cannot be signed now. None in a stand-in.
    SignedCommand? SignTrust(byte[]? machinePublic, string machine, string question, string choice, string request) => null;
    // An escaped approval's confirmation (#803), signed as for SignTrust, for that session, question,
    // what was read (EscapedText.Shown) and the answer's request, as of when its button was pressed.
    // Null when it cannot be signed now.
    SignedCommand? SignEscapedApproval(byte[]? machinePublic, string machine, string session, string question, string shown, string request, DateTimeOffset pressed) => null;
    // An Update now press (#1159), signed as for SignTrust, for that machine alone: the release
    // shown, and what the confirmation showed (accept, null on a quiet machine). uncheckedPolicy:
    // the person confirmed PolicyLine (#3307). Null when it cannot be signed now. None in a stand-in.
    SignedCommand? SignUpdateNow(byte[]? machinePublic, string machine, string release, UpdateBusy? accept, string request, bool uncheckedPolicy = false) => null;
    // A manage.agents.set press (Phase 1, #6382), signed as for SignTrust, for that machine alone with those args. None in a stand-in.
    SignedCommand? SignAgents(byte[]? machinePublic, string machine, JsonElement args, string request) => null;
    // This app's own device id on the relay, which a machine approves to answer folder-trust
    // questions from; and the people's devices (the PWA, this app elsewhere) the relay lists now.
    string? DeviceId => null;
    IReadOnlyList<FleetHost> People => [];
}

// The account's other machines, kept in step with the relay's presence: a machine for each
// host online, other than this machine's own (which the app reaches over its pipe), each with
// a connection that subscribes as the app's own does. A machine whose host leaves while the
// relay link stays up on the same account stays, offline, with its cards (#269): a host's relay
// link drops for a few seconds now and then (a restart, an update, a flaky network), and its
// sessions, the one open and the machine's tab vanishing and coming back each time was worse
// than useless. It goes once forgotten or gone OfflineKeep, and with every other machine when
// the account changes or there is none (signed out, refused, another copy of the app). While
// the relay connection itself is down, every machine stays as it was and reconnects when it is
// back.
public sealed class Fleet : IAsyncDisposable
{
    // How long a machine that left the relay's presence keeps its rows, offline and not to be
    // acted on, before they go and it is listed only as offline (the roster's list, #50). Long
    // enough for a restart, an update or a network blip, the drops #269 saw lasting about 20 s;
    // short enough that a machine switched off does not sit in the list as if it might answer.
    // The PWA keeps one as long (pwa/js/host-session.js).
    public static readonly TimeSpan OfflineKeep = TimeSpan.FromMinutes(15);

    // How long a machine whose host refused this device waits before asking again, unless the
    // account's machines change, it comes back online or it is opened first (#602): what refused
    // it changes only at that machine, and asking every 5 s cost a channel handshake each time.
    public static readonly TimeSpan RefusedRetryDelay = TimeSpan.FromMinutes(5);

    readonly IFleetLink link;
    readonly MainViewModel main;
    readonly IUiDispatcher ui;
    readonly Func<FleetHost, Machine> create;
    readonly TimeProvider time;
    readonly Dictionary<string, Machine> machines = new(StringComparer.Ordinal);
    bool disposed;
    // The offline list last read from a relay with a roster, for this account: a machine gone from
    // the next one without coming online was forgotten.
    IReadOnlyList<KnownMachine>? lastOffline;
    // The account's hosts, online and offline, as last read: a change asks refused hosts again.
    string? lastRoster;
    int account;

    public Fleet(IFleetLink link, MainViewModel main, IUiDispatcher ui, Func<FleetHost, Machine> create, TimeProvider? time = null)
    {
        this.link = link;
        this.main = main;
        this.ui = ui;
        this.create = create;
        this.time = time ?? TimeProvider.System;
        link.Changed += () => ui.Post(Sync);
        main.LocalChanged += Sync;
        main.AttachFleet(this);
    }

    public FleetState State => link.State;
    public string? Detail => link.Detail;
    public int Count => machines.Count;

    // Raised on the UI thread when the link's state changes.
    public event Action? Changed;

    // Raised on the UI thread when the machines come from another account (or relay): what was
    // learnt from the last one's machines (sessions to bring over) is not this one's.
    public event Action? AccountChanged;
    public int Account => account;

    // Every host the relay last said is online, this machine's own among them, as one value that
    // changes when they do: the hosts session transfer asks (TransferSourcesAsync).
    public string Presence { get; private set; } = "";
    // Raised on the UI thread when Presence changes.
    public event Action? PresenceChanged;

    // What the Sessions page says about the other machines, when there is something to say.
    // Nothing while this machine's own host is not there: the banner already says so, and the
    // account comes from it.
    public string? Note => !main.Connected ? null : link.State switch
    {
        FleetState.Off => null,
        FleetState.SignedOut => $"Your other machines appear here once this machine's {Product.HostName} is signed in to the relay (Settings).",
        FleetState.Connecting => $"Connecting to your other machines…{(Detail is { Length: > 0 } d ? $" ({d})" : "")}",
        FleetState.Refused => $"The relay refused this app: {Detail}. Sign this machine's {Product.HostName} in again in Settings.",
        FleetState.Elsewhere => Detail,
        _ => null,
    };

    public void Start() => link.Start();

    public Task<IReadOnlyList<TransferSource>> TransferSourcesAsync(string target, CancellationToken ct, bool fresh = true) => link.TransferSourcesAsync(target, ct, fresh);
    public Task<string?> ForgetAsync(string machineId, CancellationToken ct) => link.ForgetAsync(machineId, ct);
    public SignedCommand? SignTransfer(TransferSource from, string session, string to) => link.SignTransfer(from, session, to);
    public SignedCommand? SignTrust(byte[]? machinePublic, string machine, string question, string choice, string request) => link.SignTrust(machinePublic, machine, question, choice, request);
    public SignedCommand? SignUpdateNow(byte[]? machinePublic, string machine, string release, UpdateBusy? accept, string request, bool uncheckedPolicy = false)
    {
        var signed = link.SignUpdateNow(machinePublic, machine, release, accept, request, uncheckedPolicy);
        // Remember before sending: the press's reply may be lost, and its update row is replaced
        // on reconnect. The machine survives that reconnect, but not sign-out or forgetting.
        if (signed is not null) { main.MachineOf(machine)?.NowPresses.Add(request); }
        return signed;
    }
    public SignedCommand? SignAgents(byte[]? machinePublic, string machine, JsonElement args, string request) => link.SignAgents(machinePublic, machine, args, request);
    public string? DeviceId => link.DeviceId;
    public IReadOnlyList<FleetHost> People => link.People;

    // How long after a change that may move a role's seat (the link coming up, a session started or gone) the seats
    // are read again: a burst of them reads once. A seat taken by a successor moves the role's row to it.
    public static readonly TimeSpan SeatsDelay = TimeSpan.FromSeconds(1);
    bool seatsUp;
    bool seatsDue;

    // On the UI thread.
    public void ReadSeatsSoon()
    {
        if (disposed || !seatsUp || seatsDue) { return; }
        seatsDue = true;
        _ = ReadSeatsAsync();
    }

    async Task ReadSeatsAsync()
    {
        JsonElement? seats = null;
        int account;
        try
        {
            await Task.Delay(SeatsDelay, time).ConfigureAwait(false);
            // Due again from here: a change while the seats are read reads them once more after.
            ui.Post(() => seatsDue = false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            account = link.Account;
            seats = await link.SeatsAsync(cts.Token).ConfigureAwait(false);
        }
        // A read that fails leaves the holders as they were; the next change reads again.
        catch (Exception) { ui.Post(() => seatsDue = false); return; }
        // Seats read under an account a switch has since left are that account's, never the next one's.
        if (seats is { } s) { ui.Post(() => { if (!disposed && link.Account == account) { main.SetRoleHolders(RoleSeats.HoldersFrom(s)); } }); }
    }

    // This machine's own host reached through the relay, as a device reaches it, for what the pipe
    // does not carry: a session transfer is only ever launched on a channel through the relay
    // (v1-transfer.md), whose peer is the device that signed it. Made when first needed, and only
    // for sending: it follows no sessions, which the pipe shows. Null while this machine's id or
    // the relay is not known.
    Machine? loopback;
    string? loopbackFor;

    // Raised on the UI thread when the loopback's connection changes (what it offers, chiefly).
    public event Action? LoopbackChanged;

    // The loopback if made, without making it.
    public Machine? CurrentLoopback => loopback;

    public Machine? Loopback()
    {
        if (disposed || main.LocalMachineId is not { } me || link.State != FleetState.Connected) { return null; }
        if (loopback is not null && loopbackFor == me) { return loopback; }
        DropLoopback();
        var conn = new HostConnection(ct => link.OpenAsync(me, ct), ui) { Subscribes = false, RetryDelay = TimeSpan.FromSeconds(5), RefusedRetryDelay = RefusedRetryDelay };
        conn.Changed += () => LoopbackChanged?.Invoke();
        loopback = new Machine(Machine.LocalKey, conn, new CardContext { Deliveries = new Deliveries(conn, ui), Folds = new FoldStore(null), Capabilities = () => conn.Capabilities, Host = conn });
        loopbackFor = me;
        conn.Start();
        return loopback;
    }

    void DropLoopback()
    {
        if (loopback is not { } was) { return; }
        loopback = null;
        loopbackFor = null;
        _ = was.Host.DisposeAsync().AsTask();
        LoopbackChanged?.Invoke();
    }

    // On the UI thread.
    void Sync()
    {
        if (disposed) { return; }
        Changed?.Invoke();
        // Without this machine's own id the list could take its host for another machine's.
        if (main.LocalMachineId is not { } me) { return; }
        // One consistent reading of the link: its account and state, the hosts, and the account and
        // state again. The link changes them from its own thread (connecting, dropping, switching),
        // each change announced, so a pass that saw one under it does nothing and the next pass,
        // already on its way, reads again. Otherwise an empty list read just before a reconnect
        // published its presence would be taken, with the state read after, for every machine gone.
        var now = link.Account;
        var state = link.State;
        // The hosts and the offline list as one reading of the relay. Inside the same reading as the
        // rest: an offline list taken after the recheck could be a dropped link's null with the
        // state still read as Connected, and clear the list it should keep.
        var (present, offline) = link.Snapshot;
        var from = link.AccountId;
        var hosts = present.Where(h => h.Id != me).ToDictionary(h => h.Id, StringComparer.Ordinal);
        if (link.Account != now || link.State != state) { return; }
        var up = state == FleetState.Connected;
        if (up != seatsUp || now != account) { seatsUp = up; if (up) { ReadSeatsSoon(); } }
        var presence = string.Join(',', present.Select(h => h.Id).Order(StringComparer.Ordinal));
        if (presence != Presence) { Presence = presence; PresenceChanged?.Invoke(); }
        // The account's machines changed (one came or went, was added or forgotten): a host that
        // refused this device is asked again now rather than minutes from now, since what refused
        // it may have changed with them (#602). Hosts only, so a phone coming and going wakes none.
        var roster = presence + "|" + string.Join(',', (offline ?? []).Select(k => k.Id).Order(StringComparer.Ordinal));
        if (roster != lastRoster)
        {
            lastRoster = roster;
            foreach (var m in machines.Values) { m.Host.RetryNow(); }
            loopback?.Host.RetryNow();
        }
        // Another account's machines all go before this one's are listed: a device id in both would
        // otherwise stay as it was, listed for the last account, with what it reported for that one.
        var switched = now != account;
        if (switched)
        {
            foreach (var (id, gone) in machines.ToList())
            {
                machines.Remove(id);
                main.Remove(gone.Key);
                _ = gone.DisposeAsync().AsTask();
            }
        }
        foreach (var (id, h) in hosts)
        {
            if (machines.TryGetValue(id, out var known))
            {
                if (known.PresenceName != h.Name)
                {
                    known.PresenceName = h.Name;
                    main.Renamed(known);
                }
                if (known.Offline)
                {
                    known.BackOnline();
                    main.Restale(known);
                }
                continue;
            }
            var m = create(h);
            m.PresenceName = h.Name;
            // Each machine, not the fleet, carries its account: the last account's machines are
            // still listed while the next one's are added, and leave one at a time.
            m.ListedFor = from;
            machines[id] = m;
            main.Add(m);
            m.Host.Start();
        }
        // Only a relay connection that is down for now, to the same account, keeps every machine as
        // it was. Otherwise the list is the answer: presence while connected, and none when there is
        // no account to find them through (signed out, refused), the account is another one now, or
        // another copy of the app shows them instead.
        account = now;
        if (switched) { DropLoopback(); AccountChanged?.Invoke(); }
        // The roster and presence of one reading: every machine the account has, online or not, so
        // usage read by any other (forgotten while this app was closed, too) goes. None while there
        // is no current one (reconnecting, elsewhere, refused): an old list would hide a machine that
        // joined since, and the hosts already leave out what forgotten machines read.
        main.Roster(state == FleetState.Connected && offline is not null ? [.. present.Select(h => h.Id), .. offline.Select(k => k.Id)] : null, from);
        if (state == FleetState.Connecting && !switched) { return; }
        // This machine's own host is never listed: the banner says when it is not running.
        var listed = state == FleetState.Connected ? (offline ?? []).Where(k => k.Id != me && !hosts.ContainsKey(k.Id)).ToList() : [];
        main.SetOffline(listed, ForgetAsync, time, fresh: switched);
        // A machine that leaves the offline list without coming online was forgotten, from this
        // device or another (pwa/js/forget.js, vanished): only between two lists from a relay with a
        // roster, of one account. Its usage readings go with it (#172), and so does a machine kept
        // offline with its rows.
        var forgotten = new HashSet<string>(StringComparer.Ordinal);
        if (state == FleetState.Connected && !switched && lastOffline is not null && offline is not null)
        {
            foreach (var id in lastOffline.Select(k => k.Id).Except(offline.Select(k => k.Id)).Where(id => !hosts.ContainsKey(id) && id != me))
            {
                main.Forgotten(id);
                forgotten.Add(id);
            }
        }
        if (switched) { lastOffline = null; }
        if (state == FleetState.Connected) { lastOffline = offline; }
        var at = time.GetUtcNow();
        foreach (var id in machines.Keys.Where(id => !hosts.ContainsKey(id)).ToList())
        {
            var m = machines[id];
            // Left while the link is up on this account (a switch has already taken the last
            // account's): kept, offline, until forgotten or gone too long (#269).
            if (state == FleetState.Connected && !forgotten.Contains(id) && (m.OfflineSince is not { } since || at - since < OfflineKeep))
            {
                if (!m.Offline)
                {
                    m.GoOffline(at);
                    main.Restale(m);
                }
                continue;
            }
            machines.Remove(id);
            main.Remove(m.Key);
            _ = m.DisposeAsync().AsTask();
        }
        Expire(at);
    }

    // Wakes the fleet when the first machine kept offline has been gone OfflineKeep, so its rows go
    // then, however quiet the relay is meanwhile.
    ITimer? expiry;
    DateTimeOffset? expiresAt;

    void Expire(DateTimeOffset now)
    {
        var next = machines.Values.Select(m => m.OfflineSince).OfType<DateTimeOffset>().Select(s => s + OfflineKeep).DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
        if (next == DateTimeOffset.MaxValue) { expiry?.Dispose(); expiry = null; expiresAt = null; return; }
        if (expiresAt == next) { return; }
        expiry?.Dispose();
        expiresAt = next;
        var due = next - now;
        expiry = time.CreateTimer(_ => ui.Post(() => { expiresAt = null; Sync(); }), null, due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        expiry?.Dispose();
        if (loopback is { } lb) { loopback = null; await lb.Host.DisposeAsync(); }
        foreach (var m in machines.Values) { await m.DisposeAsync(); }
        machines.Clear();
        await link.DisposeAsync();
    }
}

// When the relay link should look at this machine's host's account again: the host signed in
// to another account or relay, came back, or finished a sign-in (even to the same account and
// relay, which is how a person brings the other machines back after another copy of the app
// took the connection over). A poke only makes the link read the account; it reconnects only if
// it needs to.
public sealed class LocalAccountWatch
{
    (string?, string?) account;
    bool up;
    bool signingIn;

    public LocalAccountWatch(HostStatus? status, bool connected) => (account, up, signingIn) = (Of(status), connected, status?.SignIn.State == SignInState.Pending);

    static (string?, string?) Of(HostStatus? s) => (s?.Account?.AccountId, s?.Relay.Url);

    // On each change of the host connection: whether to poke the link.
    public bool Next(HostStatus? status, bool connected)
    {
        var now = Of(status);
        var back = !up && connected;
        var signing = status?.SignIn.State == SignInState.Pending;
        var signedIn = signingIn && !signing && status?.SignIn.State != SignInState.Failed && status?.Account is not null;
        (up, signingIn) = (connected, signing);
        if (now == account && !back && !signedIn) { return false; }
        account = now;
        return true;
    }
}

// The fleet through the relay, as a device of its own (kind "app") on the account this
// machine's host signed in to: the host hands the app its account (host.relay.account, for the
// app alone), and the app proves its own key, so it needs no second sign-in and never shares
// the host's identity. It serves nothing; it only opens channels, as the PWA does.
public sealed class RelayFleetLink : IFleetLink, ITimingsLink
{
    readonly Func<CancellationToken, Task<RelayAccount?>> account;
    readonly P256KeyPair key;
    readonly string name;
    readonly Action<string> log;
    readonly Func<bool> claim;
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim poke = new(0);
    // Hosts' keys from earlier channels, kept across relay connections, so a reconnect after sleep
    // opens each with IK and has its hello answered in the handshake (#603).
    readonly KnownResponders responders = new();
    readonly AppTimings timings;
    Task loop = Task.CompletedTask;
    volatile Current? current;
    volatile StateNow state = new(FleetState.SignedOut, null);

    sealed record Current(RelayClient Relay, ChannelHub Hub, string AccountId, string Token);
    sealed record StateNow(FleetState State, string? Detail);

    // claim: whether this copy of the app may hold the relay link, which one copy per person may
    // (App.xaml.cs keeps a lock across Windows sessions); asked again at each recheck until it may.
    public RelayFleetLink(Func<CancellationToken, Task<RelayAccount?>> account, P256KeyPair key, string name, Action<string>? log = null, Func<bool>? claim = null)
    {
        this.account = account;
        this.key = key;
        this.name = name;
        this.log = log ?? (_ => { });
        this.claim = claim ?? (() => true);
        timings = new AppTimings(log: this.log);
        Blobs = new RelayBlobStore(() => current?.Relay);
    }

    public IBlobStore Blobs { get; }

    public const string ElsewhereNote = "Your other machines are shown by this app in another of your Windows sessions. Close it there and they appear here.";
    public const string ReplacedNote = $"Another copy of this app, with this app's key, took over the connection to your other machines. They come back here when this machine's {Product.HostName} signs in again or restarts, or when this app is opened again.";

    // How long to wait for a sign-in that has not happened, before asking again.
    public TimeSpan Recheck { get; init; } = TimeSpan.FromSeconds(30);

    public string DeviceId => Wire.DeviceId(key.Public);
    public FleetState State => state.State;
    public string? Detail => state.Detail;
    public event Action? Changed;

    int accountGeneration;
    RelayAccount? tried;
    public int Account => Volatile.Read(ref accountGeneration);
    public string? AccountId => current?.AccountId;

    // The connected relay client, or null while there is none (Send feedback's sender).
    public RelayClient? Relay => current?.Relay;

    public Task ReportTimingsAsync(Func<IReadOnlyList<TurnTiming>> drain)
    {
        return current is { } c ? timings.PostAsync(c.Relay.Relay, c.Token, drain, stop.Token) : Task.CompletedTask;
    }

    public TimeSpan? TimingsDueIn => current is null ? null : timings.DueIn;

    public IReadOnlyList<FleetHost> Hosts => current is { } c ? HostsOf(c, c.Relay.Presence) : [];

    static IReadOnlyList<FleetHost> HostsOf(Current c, IReadOnlyList<PresenceEntry> presence) =>
        [.. presence.Where(p => p.Kind == "host" && p.Id != c.Relay.DeviceId).Select(p => new FleetHost(p.Id, p.Name))];

    public IReadOnlyList<KnownMachine>? Offline => current?.Relay.Known;

    // Capture one presence message rather than mix the lists from before and after a reconnect.
    public (IReadOnlyList<FleetHost> Hosts, IReadOnlyList<KnownMachine>? Offline) Snapshot
    {
        get
        {
            if (current is not { } c) { return ([], null); }
            var snap = c.Relay.Snapshot;
            return (HostsOf(c, snap.Presence), snap.Known);
        }
    }

    // As a person's device (kind "app"), which the relay requires of a forget.
    public async Task<string?> ForgetAsync(string machineId, CancellationToken ct) =>
        current is { } c ? await c.Relay.ForgetAsync(machineId, ct) : "unreachable";

    // As a person's device, which may read every seat of its account (RoleSeatIngress).
    public async Task<JsonElement?> SeatsAsync(CancellationToken ct)
    {
        if (current is not { } c || !c.Relay.Capabilities.Contains(RoleSeats.Capability)) { return null; }
        var r = await c.Relay.SeatRequestAsync(id => new { t = "seat-read", id }, ct);
        if (r.TryGetProperty("error", out var e) && e.ValueKind != JsonValueKind.Null) { return null; }
        return r.TryGetProperty("seats", out var seats) ? seats : null;
    }

    public IReadOnlyList<FleetHost> People => current is { } c
        ? [.. c.Relay.Presence.Where(p => p.Kind is "pwa" or "app").Select(p => new FleetHost(p.Id, p.Name))]
        : [];

    public void Start() => loop = Task.Run(() => RunAsync(stop.Token));

    // Something may have changed what the account is (this machine's host signed in): look
    // again now rather than at the next recheck.
    public void Poke() => poke.Release();

    void Set(FleetState s, string? detail)
    {
        if (state.State == s && state.Detail == detail) { return; }
        state = new StateNow(s, detail);
        Changed?.Invoke();
    }

    async Task RunAsync(CancellationToken ct)
    {
        var backoff = new ReconnectBackoff();
        while (!ct.IsCancellationRequested)
        {
            if (!claim())
            {
                Set(FleetState.Elsewhere, ElsewhereNote);
                await WaitAsync(Recheck, ct);
                continue;
            }
            RelayAccount? a;
            try { a = await account(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                Set(FleetState.Connecting, e.Message);
                await WaitAsync(Recheck, ct);
                continue;
            }
            if (a is null || !Uri.TryCreate(a.Relay, UriKind.Absolute, out var relayUri))
            {
                Set(FleetState.SignedOut, null);
                await WaitAsync(Recheck, ct);
                continue;
            }
            // Another account or relay than the one tried last: what was shown for that one goes
            // now, not when (or if) this one connects.
            if (tried is { } was && (was.Relay != a.Relay || was.AccountId != a.AccountId))
            {
                Interlocked.Increment(ref accountGeneration);
                Changed?.Invoke();
            }
            tried = a;
            var switched = false;
            var replaced = false;
            int? endedWith = null;
            string? endedWhy = null;
            try
            {
                Set(FleetState.Connecting, null);
                await using var relay = await RelayClient.ConnectAsync(relayUri, a.Token, key, name, "app", ct);
                var hub = new ChannelHub(relay, key, name, "app") { JsonOptions = ProtocolJson.Options, KnownPeers = responders };
                relay.PresenceChanged += _ => Changed?.Invoke();
                current = new Current(relay, hub, a.AccountId, a.Token);
                Set(FleetState.Connected, $"as {relay.Login}");
                log($"connected to the relay as {relay.Login} ({Wire.DeviceId(key.Public)[..8]})");
                backoff.Reset();
                switched = await HoldAsync(relay, a, ct);
                (endedWith, endedWhy) = ((int?)relay.CloseStatus, relay.CloseReason);
                replaced = !switched && endedWith == CloseCodes.Replaced;
                log(switched ? "this machine's host is on another account or relay now: following it" : $"the relay connection ended: {(int?)relay.CloseStatus} {relay.CloseReason}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (RelayRefusedException e) when (e.Code is CloseCodes.AuthFailed or CloseCodes.ProofFailed)
            {
                log($"the relay refused the app: {e.Message}");
                Set(FleetState.Refused, "the account's sign-in is no longer accepted");
                current = null;
                Changed?.Invoke();
                await WaitAsync(Recheck, ct);
                continue;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // A relay restarting before ready (1012) still spreads this retry, as after one.
                if (e is RelayRefusedException refused) { (endedWith, endedWhy) = (refused.Code, refused.Reason); }
                log($"the relay connection failed: {e.Message}");
                Set(FleetState.Connecting, e.Message);
            }
            // Not Connected before the hosts go: an empty list while Connected says every
            // machine left, and Fleet would drop their cards over a relay blip.
            if (replaced) { Set(FleetState.Elsewhere, ReplacedNote); }
            else if (state.State == FleetState.Connected) { Set(FleetState.Connecting, "reconnecting"); }
            current = null;
            Changed?.Invoke();
            if (switched) { continue; }
            if (replaced)
            {
                // Another copy of the app with this key connected (this person's other Windows
                // session): reconnecting would take it back, and that copy would do the same, each
                // evicting the other every second. As the host does, wait to be asked: a poke, when
                // this machine's host signs in again or comes back.
                log("another copy of this app took over its relay connection; not reconnecting until this machine's host signs in again or restarts");
                try { await poke.WaitAsync(ct); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            await WaitAsync(backoff.Next(), ct);
        }
    }

    // While connected, until the relay connection ends (false) or this machine's host is signed
    // in to another account or relay (true). A poke is only a hint that it may be: the account
    // is read again and compared.
    async Task<bool> HoldAsync(RelayClient relay, RelayAccount now, CancellationToken ct)
    {
        while (true)
        {
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var poked = poke.WaitAsync(wake.Token);
            var first = await Task.WhenAny(relay.Completion, poked);
            if (first != poked)
            {
                // Cancel the losing wait, so it cannot take a later poke meant for the next one.
                wake.Cancel();
                try { await poked; } catch (OperationCanceledException) { }
                return false;
            }
            ct.ThrowIfCancellationRequested();
            RelayAccount? then;
            try { then = await account(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Not knowing is not a change: keep the connection that works.
                log($"could not read this machine's account again: {e.Message}");
                continue;
            }
            if (then is null || then.Relay != now.Relay || then.AccountId != now.AccountId) { return true; }
        }
    }

    async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await poke.WaitAsync(delay, ct); }
        catch (OperationCanceledException) { }
    }

    public async Task<IClientChannel> OpenAsync(string hostId, CancellationToken ct)
    {
        if (current is not { } c) { throw new HostNotRunningException("not connected to the relay"); }
        if (!c.Relay.Presence.Any(p => p.Id == hostId)) { throw new HostNotRunningException("the machine is offline"); }
        try
        {
            // A host too old to name its run in hello is known by nothing better than this channel:
            // the relay's presence can arrive out of order, so when it joined could name the run
            // before a restart, and a lost launch would go to the new one too.
            // HostConnection's hello goes first, exactly as it sends it (asking for hello.changed): a
            // host that takes it early answers it in the handshake (#603). Asked any other way, it
            // is sent once open as before.
            return new RelayClientChannel(c.Hub, await c.Hub.OpenAsync(hostId, TimeSpan.FromSeconds(15), new EarlyRequest(Ops.Hello, new { changes = true })).WaitAsync(ct));
        }
        // Whatever ends a handshake (ChannelHub.EndsChannel: a malformed introduction too) is the
        // machine not answering for now; the connection loop tries again rather than stopping.
        catch (Exception e) when (e is TimeoutException or IOException or System.Net.WebSockets.WebSocketException || ChannelHub.EndsChannel(e))
        {
            throw new HostNotRunningException($"the machine did not answer through the relay ({e.Message})", e);
        }
    }

    // Every host in the relay's presence but the target (this machine's own included: it can be a
    // source too), asked at once, each over a short channel of its own. Not fresh, only a host not
    // yet answered is asked: machines coming and going ask no other (#7697). A short channel hears
    // no notice of a change, so the Launch page opening asks fresh.
    public async Task<IReadOnlyList<TransferSource>> TransferSourcesAsync(string target, CancellationToken ct, bool fresh = true)
    {
        if (current is not { } c) { return []; }
        var hosts = c.Relay.Presence.Where(p => p.Kind == "host" && p.Id != c.Relay.DeviceId).ToList();
        Dictionary<string, TransferSource?> known;
        lock (answersLock)
        {
            // Per connection: another account, or the relay again, starts over.
            if (answers.For != c) { answers = (c, []); }
            foreach (var gone in answers.Of.Keys.Except(hosts.Select(h => h.Id)).ToList()) { answers.Of.Remove(gone); }
            known = fresh ? [] : new(answers.Of);
        }
        var found = await Task.WhenAll(hosts.Where(h => h.Id != target).Select(async h =>
        {
            if (known.TryGetValue(h.Id, out var had)) { return had; }
            try
            {
                await using var ch = await OpenAsync(h.Id, ct);
                var got = await Transfers.AskAsync(ch, ch is RelayClientChannel { Channel.PeerStatic: { } k } ? [.. k] : null, h.Id, h.Name, SourceOptionsTimeout, ct);
                // Kept, a host that serves none too; one that failed is asked again next time.
                lock (answersLock) { if (answers.For == c) { answers.Of[h.Id] = got; } }
                return got;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                log($"{h.Name} offered no sessions to bring over: {e.Message}");
                return null;
            }
        }));
        return [.. found.OfType<TransferSource>()];
    }

    readonly object answersLock = new();
    (Current? For, Dictionary<string, TransferSource?> Of) answers = (null, []);

    // launch.options can take a minute on a slow machine (LaunchViewModel.OptionsTimeout).
    public TimeSpan SourceOptionsTimeout { get; init; } = TimeSpan.FromSeconds(90);

    // Signed with this app's own device key, for the machine the session is on: only for the key its link's handshake proved for it.
    public SignedCommand? SignTransfer(TransferSource from, string session, string to) =>
        from.Key.Length > 0 && Wire.DeviceId(from.Key) == from.HostId
            ? Transfers.Sign(key, from.Key, session, to, DateTimeOffset.UtcNow, Guid.NewGuid().ToString())
            : null;

    // Only for the key the channel's handshake proved for that machine.
    public SignedCommand? SignTrust(byte[]? machinePublic, string machine, string question, string choice, string request) =>
        machinePublic is { } k && Wire.DeviceId(k) == machine
            ? Transfers.SignCommand(key, k, TrustProtocol.Action(choice), question, machine, DateTimeOffset.UtcNow, request)
            : null;

    public SignedCommand? SignEscapedApproval(byte[]? machinePublic, string machine, string session, string question, string shown, string request, DateTimeOffset pressed) =>
        machinePublic is { } k && Wire.DeviceId(k) == machine
            ? Transfers.SignCommand(key, k, EscapedApproval.Action, session, machine, pressed, request, question, shown)
            : null;

    public SignedCommand? SignUpdateNow(byte[]? machinePublic, string machine, string release, UpdateBusy? accept, string request, bool uncheckedPolicy = false) =>
        machinePublic is { } k && Wire.DeviceId(k) == machine
            ? Transfers.SignUpdateNow(key, k, release, accept, DateTimeOffset.UtcNow, request, uncheckedPolicy)
            : null;

    public SignedCommand? SignAgents(byte[]? machinePublic, string machine, JsonElement args, string request) =>
        machinePublic is { } k && Wire.DeviceId(k) == machine ? Transfers.SignAgents(key, k, args, DateTimeOffset.UtcNow, request) : null;

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await loop; } catch (Exception) { }
    }
}

// Every machine's usage as one list (pwa/js/usage.js, mergeUsage): one row per allowance (an
// agent and its account), carrying the freshest reading any machine has. A reading outranks a
// failure however new, since a failure is stamped with when the attempt was made; a failure
// newer than the reading is still the latest word on why nothing fresher exists. A reading that
// names no account is a row of its own for each machine that read it (UsageShare.Key).
public static class UsageMerge
{
    public static UsageReport Merge(IEnumerable<UsageReport> reports)
    {
        var entries = Combine(reports);
        // Two rows of one agent with no account to name either (Claude names none) would look
        // the same: a few characters of the key keep them apart, only when there is something
        // to keep apart.
        var perAgent = entries.GroupBy(e => e.Agent).ToDictionary(g => g.Key, g => g.Count());
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is { Account: null, AccountKey: { Length: >= 4 } k } e && perAgent[e.Agent] > 1) { entries[i] = e with { Account = $"#{k[..4]}" }; }
        }
        return new UsageReport(entries);
    }

    // One entry per allowance, as Merge, without the names it adds for showing them.
    public static List<AgentUsage> Combine(IEnumerable<UsageReport> reports) =>
        [.. Slots(reports).Select(s => s.Reading is not { } r ? s.Failure!
            : s.Failure is { Error: { Length: > 0 } why } f && f.MeasuredAt > r.MeasuredAt ? r with { Error = why } : r)];

    // Each allowance's latest reading, and its latest failure where that is newer, as separate
    // entries with their own times: what is kept (#172). Combined into one, a failure's error would
    // take the reading's time, and go with it at 14 days while the failure itself still stands.
    public static List<AgentUsage> Latest(IEnumerable<UsageReport> reports) =>
        [.. Slots(reports).SelectMany(s => s.Reading is not { } r ? [s.Failure!]
            : s.Failure is { } f && f.MeasuredAt > r.MeasuredAt ? new[] { r, f } : [r])];

    // Of two taken at the same moment, the one from the report given first.
    static IEnumerable<(AgentUsage? Reading, AgentUsage? Failure)> Slots(IEnumerable<UsageReport> reports)
    {
        var slots = new Dictionary<string, (AgentUsage? Reading, AgentUsage? Failure)>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var a in Current([.. reports.SelectMany(r => r.Agents)]))
        {
            var key = UsageShare.Key(a);
            if (!slots.TryGetValue(key, out var slot)) { order.Add(key); }
            if (a.Windows.Count > 0)
            {
                if (slot.Reading is null || slot.Reading.MeasuredAt < a.MeasuredAt) { slot.Reading = a; }
            }
            else if (slot.Failure is null || slot.Failure.MeasuredAt < a.MeasuredAt) { slot.Failure = a; }
            slots[key] = slot;
        }
        return order.Select(k => slots[k]);
    }

    // One machine's readings of an agent that name an account and that name none are never shown
    // side by side: whichever kind it took last stands for it (#200). Codex alternates between them,
    // a probe's keyed reading while idle and its transcripts' keyless ones while a session runs, and
    // kept apart they were one allowance shown twice, the older of the two going stale beside it.
    // A failure is held to the same rule: a sign-out older than the other kind's last reading is
    // history, and one newer than it still stands; of two failures of the two kinds and no reading
    // newer than either, the later stands. Entries of the two kinds measured at the same moment go
    // to whichever was reported first, as two readings of one account do.
    static IEnumerable<AgentUsage> Current(List<AgentUsage> all)
    {
        static (AgentKind, string?) Of(AgentUsage a) => (a.Agent, a.ReadBy?.Id);
        var newest = new Dictionary<((AgentKind, string?) Machine, bool Keyless), (DateTimeOffset At, int Order)>();
        var failed = new Dictionary<((AgentKind, string?) Machine, bool Keyless), (DateTimeOffset At, int Order)>();
        for (var i = 0; i < all.Count; i++)
        {
            var a = all[i];
            var latest = a.Windows.Count == 0 ? failed : newest;
            var kind = (Of(a), UsageShare.Keyless(a));
            if (!latest.TryGetValue(kind, out var n) || a.MeasuredAt > n.At) { latest[kind] = (a.MeasuredAt, i); }
        }
        return all.Where((a, i) =>
        {
            var otherKind = (Of(a), !UsageShare.Keyless(a));
            var read = newest.TryGetValue(otherKind, out var other);
            if (a.Windows.Count == 0)
            {
                if (read && a.MeasuredAt <= other.At) { return false; }
                return !failed.TryGetValue(otherKind, out var f) || a.MeasuredAt > f.At || (a.MeasuredAt == f.At && i < f.Order);
            }
            return !read || a.MeasuredAt > other.At || (a.MeasuredAt == other.At && i < other.Order);
        });
    }

    // A machine's own readings, marked as taken by it, so a client can say where each one came from
    // once they are merged and kept (#172). Readings it passed on from other machines already say.
    public static UsageReport ReadOn(UsageReport report, MachineInfo? machine) => machine is null || report.Agents.All(a => a.ReadBy is not null)
        ? report
        : new UsageReport([.. report.Agents.Select(a => a.ReadBy is null ? a with { ReadBy = new UsageReader(machine.Id, machine.Name) } : a)]);
}
