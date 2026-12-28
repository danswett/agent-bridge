using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public enum SessionSort { Yours, Recent, Machine }
public enum SessionOrderFailure { None, LoadFailed, SaveFailed }

// One live session as the list sees it: which machine it is on, by the machine's key.
public sealed record OrderEntry(string Machine, Session Session)
{
    public string Key => SessionOrder.KeyOf(Machine, Session.Id);
}

// A session a host removed while the app was running, for the Ended group.
public sealed record EndedSession(string Machine, Session Session, DateTimeOffset EndedAt)
{
    public string Key => SessionOrder.KeyOf(Machine, Session.Id);
}

public sealed record Arrangement(IReadOnlyList<OrderEntry> Pinned, IReadOnlyList<OrderEntry> Sessions, IReadOnlyList<EndedSession> Ended);

// The order of the sessions list, kept on this device: the person's, not the host's (ui.md §1
// principle 2 and §6.1, #164; pwa/js/session-order.js is the same, rule for rule). Sorting by
// the last update moved a card on every tool call, reasoning line and background-count change;
// with several sessions running the list reshuffled every few seconds and a click could land on
// the wrong card.
//
//   * Your order (the default): a session never placed before goes to the top of the unpinned
//     rows once, newest first when several arrive together, then stays where it is. Nothing a
//     host sends moves a row; only a move does (Alt+Up/Down, a drag, the row menu).
//   * Pinned rows sit above the rest. Most recent: meaningful activity. Machine: by machine name, then
//     your order. Each sorts within Pinned and within the rest; rows move only in Your order.
//   * A session a host removed is kept in memory as ended, for the Ended group, until the app
//     restarts. A machine that goes offline or out of view ends nothing.
//   * Unread: a new main-agent response turn since the row was last open. A session seen for the
//     first time is not news.
//
// It knows nothing of XAML: the list's markup is rewritten by #180, and this stays. A file that
// can't be read or written falls back to Most recent: an order that can't be kept would be lost
// at the next start.
public sealed class SessionOrder
{
    // Rows remembered whose sessions aren't shown now: enough for several busy machines, and
    // bounded so the file never grows without end.
    const int MaxKeys = 300;
    const int MaxEnded = 20;

    readonly string? path;
    readonly TimeProvider time;
    readonly State state;
    readonly Dictionary<string, (Session Session, DateTimeOffset At)> activity = new(StringComparer.Ordinal);
    List<EndedSession> ended = [];
    // What the last Arrange showed, by group: moves are among the rows on screen, not among rows
    // remembered for sessions that aren't shown.
    List<string> shownPinned = [];
    List<string> shownSessions = [];
    // Rows shown whose machine hasn't sent its whole list: they have no place yet to move from or to.
    HashSet<string> pending = new(StringComparer.Ordinal);
    bool seenDirty;
    bool ownEdit;
    // Role continuity (#4977 R9, RoleSeats): which session (lower case) holds which role now. A held role's row is the
    // role's, so its successor inherits its place, pin and group. Every public method takes a row's own key.
    IReadOnlyDictionary<string, string> holders = new Dictionary<string, string>();

    sealed class State
    {
        public SessionSort Sort { get; set; }
        public List<string> Pinned { get; set; } = [];
        public List<string> Order { get; set; } = [];
        public Dictionary<string, string?> SeenTurns { get; set; } = [];
        public GroupRecordSet GroupRecords { get; set; } = new();
        public Dictionary<string, DateTimeOffset> GroupListed { get; set; } = [];
        public List<string> CollapsedGroups { get; set; } = [];  // this device's, never roamed
        public string? GroupDeviceTag { get; set; }
        public JsonObject? Staged { get; set; }  // a synced record written but not yet drawn (OrderSync Write, before ReleaseBatch)
        public string? Account { get; set; }  // whose Pinned, Order, GroupRecords, GroupListed and Staged these are; null is this device's own
        public Dictionary<string, Scoped> Accounts { get; set; } = [];  // the others, set aside by UseAccount; "" is this device's own
    }

    sealed class Scoped
    {
        public List<string> Pinned { get; set; } = [];
        public List<string> Order { get; set; } = [];
        public GroupRecordSet GroupRecords { get; set; } = new();
        public Dictionary<string, DateTimeOffset> GroupListed { get; set; } = [];
        public JsonObject? Staged { get; set; }
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    // path: where the order is kept, or null to keep it only while the app runs.
    public SessionOrder(string? path, TimeProvider? time = null)
    {
        this.path = path;
        this.time = time ?? TimeProvider.System;
        state = Load(path, out var failure);
        Failure = failure;
        if (!Usable) { state.Sort = SessionSort.Recent; }
        if (!Guid.TryParseExact(state.GroupDeviceTag, "N", out _)) { state.GroupDeviceTag = Guid.NewGuid().ToString("N"); }
        state.GroupRecords ??= new();
        state.GroupRecords.Rows = OrderMerge.MergeOrder(new JsonObject { ["rows"] = state.GroupRecords.Rows?.DeepClone() }, null)["rows"]!.AsObject();
        state.Staged = state.Staged is null ? null : OrderMerge.MergeOrder(state.Staged, null);
        state.CollapsedGroups ??= [];
        Groups = new(state.GroupRecords.Groups ??= [], state.GroupRecords.Membership ??= [], state.GroupListed ??= [],
            state.GroupDeviceTag, this.time, Save, key =>
            {
                if (!IsPinned(key)) { state.Order.Remove(key); state.Order.Insert(0, key); Project(key); }
            }, members =>
            {
                var moved = state.Order.Where(members.Contains).ToList();
                state.Order.RemoveAll(members.Contains);
                state.Order.InsertRange(0, moved);
                foreach (var k in moved) { Project(k); }
            }, () => shownSessions) { NextCounter = () => NextCounter(), Map = K };
    }

    // A row's key as kept: its role's, if its session holds one.
    string K(string key)
    {
        var at = key.IndexOf('\n');
        return at > 0 && key[..at] != RoleSeats.RoleHost && holders.TryGetValue(key[(at + 1)..].ToLowerInvariant(), out var role) ? RoleSeats.RoleKey(role) : key;
    }

    // holders: RoleSeats.HoldersFrom(seat-read). Takes effect at the next Arrange; false when they are as they were.
    public bool SetHolders(IReadOnlyDictionary<string, string> holders)
    {
        if (holders.Count == this.holders.Count && holders.All(p => this.holders.TryGetValue(p.Key, out var r) && r == p.Value)) { return false; }
        this.holders = new Dictionary<string, string>(holders, StringComparer.Ordinal);
        return true;
    }

    // Raised after a save that wrote a register on this device (a move, pin or group change), never for a synced record.
    public event Action? OwnEdited;
    // Raised after ApplyBatch draws a synced record: redraw the list.
    public event Action? BatchApplied;
    // Raised after UseAccount draws another account's order, its role holders dropped: read the seats again.
    public event Action? AccountUsed;

    JsonObject Drawn() => new()
    {
        ["rows"] = state.GroupRecords.Rows.DeepClone(),
        ["membership"] = JsonSerializer.SerializeToNode(state.GroupRecords.Membership),
        ["groups"] = JsonSerializer.SerializeToNode(state.GroupRecords.Groups),
    };

    // Every register this device holds, drawn or staged.
    JsonObject All() => OrderMerge.MergeOrder(Drawn(), state.Staged);

    long NextCounter()
    {
        ownEdit = true;
        return (long)OrderMerge.NextCounter(All());
    }

    // A person's move or pin is a row register, so it can roam (§5). The moved row, and any row in its list without one yet,
    // get fractional keys between their neighbours in the drawn order; a list whose keys disagree with that order, or have no
    // room left, is re-keyed whole.
    void Project(string key)
    {
        var pinned = IsPinned(key);
        var list = (pinned ? state.Pinned : state.Order).Where(k => !k.StartsWith('\n')).ToList();
        if (!list.Contains(key)) { return; }
        var rows = All()["rows"]!.AsObject();
        var keys = list.Select(k => k != key && rows[k] is JsonObject r && r["tombstone"]?.GetValueKind() != JsonValueKind.True
            && (r["value"]?["pinned"]?.GetValueKind() == JsonValueKind.True) == pinned ? r["value"]?["key"]?.ToString() : null).ToList();
        var fresh = new List<(string, string)>();
        var lo = "";
        for (var i = 0; i < list.Count; i++)
        {
            if (keys[i] is { } known)
            {
                if (string.CompareOrdinal(known, lo) <= 0) { fresh.Clear(); break; }
                lo = known;
                continue;
            }
            if (OrderRows.KeyBetween(lo, keys.Skip(i + 1).FirstOrDefault(x => x is not null)) is not { } f) { fresh.Clear(); break; }
            fresh.Add((list[i], f));
            lo = f;
        }
        if (fresh.Count == 0) { fresh = [.. list.Zip(OrderRows.Spread(list.Count))]; }
        var counter = NextCounter();
        foreach (var (k, f) in fresh)
        {
            state.GroupRecords.Rows[k] = new JsonObject
            {
                ["value"] = new JsonObject { ["key"] = f, ["pinned"] = pinned },
                ["counter"] = counter++,
                ["deviceTag"] = state.GroupDeviceTag,
            };
        }
    }

    // The order store OrderSync reconciles (session-order-roaming.md §7; pwa/js/session-order.js syncStore). Read is this
    // device's registers, drawn and staged, as a canonical record; Write stages a merged record without changing the list;
    // ApplyBatch draws it. Registers only grow by merge, so a local edit made while a record is staged survives the batch.
    public IOrderStore SyncStore(Func<int>? nowDay = null) =>
        new Store(this, nowDay ?? (() => (int)(time.GetUtcNow().ToUnixTimeMilliseconds() / 86400000)));

    sealed class Store(SessionOrder o, Func<int> nowDay) : IOrderStore
    {
        // Bound to the account drawn when made (#759 W7): a cycle still in flight after a switch fails rather than reading or
        // staging another account's registers.
        readonly string? account = o.Account;
        void Mine() { if (o.Account != account) { throw new OrderRecordException("account"); } }

        public bool Staged => o.Account == account && o.state.Staged is not null;

        public string Read()
        {
            Mine();
            var today = nowDay();
            DateLegacyTombstones(today);
            var all = o.All();
            foreach (var map in new[] { "rows", "membership" })
            {
                var m = all[map]!.AsObject();
                // This machine's own rows are keyed under the local sentinel, which means nothing on another device.
                foreach (var k in m.Select(p => p.Key).Where(k => k.StartsWith('\n') || k.StartsWith(Machine.LocalKey + "\n", StringComparison.Ordinal)).ToList()) { m.Remove(k); }
            }
            var text = OrderRecord.Canonical(OrderRecord.FromMergeForm(all, today));
            OrderRecord.ParseOrder(text);
            return text;
        }

        // A tombstone kept before tombstones carried a day gets one, once, so every export after it agrees (§7 merge
        // refuses one tombstone seen with two days). A staged copy of the same register keeps the day it already roamed with.
        void DateLegacyTombstones(int today)
        {
            var changed = false;
            foreach (var (name, map) in new[] { ("groups", o.state.GroupRecords.Groups), ("membership", o.state.GroupRecords.Membership) })
            {
                foreach (var (k, r) in map.Where(p => p.Value.Tombstone && p.Value.Day is null).ToList())
                {
                    var staged = o.state.Staged?[name]?[k];
                    var day = staged is not null && staged["tombstone"]?.GetValueKind() == JsonValueKind.True
                        && staged["counter"]?.GetValue<double>() == r.Counter && staged["deviceTag"]?.ToString() == r.DeviceTag
                        && staged["day"] is JsonValue d ? (int)d.GetValue<double>() : today;
                    map[k] = r with { Day = day };
                    changed = true;
                }
            }
            if (changed) { o.Save(); }
        }

        public void Write(string text)
        {
            Mine();
            o.Kept();
            o.state.Staged = OrderMerge.MergeOrder(o.state.Staged, OrderRecord.ToMergeForm(OrderRecord.ParseOrder(text)));
            o.Save();
            o.Kept();
        }

        public void ApplyBatch(string text)
        {
            Mine();
            o.Kept();
            var s = o.state;
            var merged = OrderMerge.MergeOrder(OrderMerge.MergeOrder(o.Drawn(), s.Staged), OrderRecord.ToMergeForm(OrderRecord.ParseOrder(text)));
            s.Staged = null;
            s.GroupRecords.Rows = merged["rows"]!.AsObject();
            foreach (var (name, map) in new[] { ("groups", s.GroupRecords.Groups), ("membership", s.GroupRecords.Membership) })
            {
                map.Clear();
                foreach (var (k, v) in merged[name]!.AsObject())
                {
                    if (v.Deserialize<GroupRegister>() is { } r) { map[k] = r; }
                }
            }
            (s.Pinned, s.Order) = OrderRows.ArrangeRows(merged, s.Pinned, s.Order);
            o.Save();
            o.BatchApplied?.Invoke();
        }
    }

    void Kept()
    {
        if (!Usable) { throw new OrderRecordException("unavailable"); }
    }

    public SessionGroups Groups { get; }

    // The order that roams is one account's (#759 W7): that account's order is drawn, and the one drawn before is set aside until its
    // account comes back. Null is this device's own order, as kept before roaming knew accounts: it never roams. Sort, unread and
    // collapse stay the device's. True when the drawn order changed.
    public string? Account => state.Account;

    public bool UseAccount(string? account)
    {
        if (state.Account == account) { return false; }
        var g = state.GroupRecords;
        state.Accounts ??= [];
        state.Accounts[state.Account ?? ""] = new()
        {
            Pinned = state.Pinned, Order = state.Order, Staged = state.Staged, GroupListed = new(state.GroupListed),
            GroupRecords = new() { Rows = g.Rows, Groups = new(g.Groups), Membership = new(g.Membership) },
        };
        var next = state.Accounts.Remove(account ?? "", out var s) ? s : new Scoped();
        state.Account = account;
        state.Pinned = (next.Pinned ?? []).Where(k => k is not null).Distinct(StringComparer.Ordinal).ToList();
        state.Order = (next.Order ?? []).Where(k => k is not null && !state.Pinned.Contains(k)).Distinct(StringComparer.Ordinal).ToList();
        state.Staged = next.Staged is null ? null : OrderMerge.MergeOrder(next.Staged, null);
        g.Rows = OrderMerge.MergeOrder(new JsonObject { ["rows"] = next.GroupRecords?.Rows?.DeepClone() }, null)["rows"]!.AsObject();
        foreach (var (to, from) in new[] { (g.Groups, next.GroupRecords?.Groups), (g.Membership, next.GroupRecords?.Membership) })
        {
            to.Clear();
            foreach (var (k, v) in from ?? []) { if (v is not null) { to[k] = v; } }
        }
        state.GroupListed.Clear();
        foreach (var (k, v) in next.GroupListed ?? []) { state.GroupListed[k] = v; }
        // The role seats read were the account before's; the next account's are read anew.
        holders = new Dictionary<string, string>(StringComparer.Ordinal);
        (shownPinned, shownSessions, pending) = ([], [], new(StringComparer.Ordinal));
        Save();
        AccountUsed?.Invoke();
        return true;
    }

    // Collapse is this device's (session-order-roaming.md §3): kept in the local file beside the order, never in the group registers.
    public bool IsGroupCollapsed(string id) => state.CollapsedGroups.Contains(id) && Groups.Items.Any(g => g.Id == id);

    public void SetGroupCollapsed(string id, bool collapsed)
    {
        if (!Groups.Items.Any(g => g.Id == id)) { throw new ArgumentOutOfRangeException(nameof(id), "Group does not exist."); }
        state.CollapsedGroups.Remove(id);
        if (collapsed) { state.CollapsedGroups.Add(id); }
        Save();
    }

    public static string KeyOf(string machine, string session) => $"{machine}\n{session}";

    // Whether the order can be kept. When it can't, the list is Most recent.
    public bool Usable => Failure == SessionOrderFailure.None;
    public SessionOrderFailure Failure { get; private set; }
    public string? FailureMessage => Failure switch
    {
        SessionOrderFailure.LoadFailed => "Your order couldn't be loaded. Restart the app to try again.",
        SessionOrderFailure.SaveFailed => "Your order couldn't be saved. Most recent is shown instead.",
        _ => null,
    };

    public SessionSort Sort
    {
        get => Usable ? state.Sort : SessionSort.Recent;
        set
        {
            if (state.Sort == value || !Enum.IsDefined(value)) { return; }
            state.Sort = value;
            Save();
        }
    }

    static State Load(string? path, out SessionOrderFailure failure)
    {
        failure = SessionOrderFailure.None;
        State? s = null;
        try
        {
            if (path is not null && File.Exists(path)) { s = JsonSerializer.Deserialize<State>(File.ReadAllText(path), Json); }
        }
        catch (JsonException) { s = null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failure = SessionOrderFailure.LoadFailed; }
        s ??= new State();
        s.Pinned = (s.Pinned ?? []).Where(k => k is not null).Distinct(StringComparer.Ordinal).ToList();
        var pins = s.Pinned.ToHashSet(StringComparer.Ordinal);
        s.Order = (s.Order ?? []).Where(k => k is not null && !pins.Contains(k)).Distinct(StringComparer.Ordinal).ToList();
        s.SeenTurns = new Dictionary<string, string?>(s.SeenTurns ?? [], StringComparer.Ordinal);
        if (!Enum.IsDefined(s.Sort)) { s.Sort = SessionSort.Yours; }
        return s;
    }

    public bool IsPinned(string key) => state.Pinned.Contains(K(key), StringComparer.Ordinal);

    // Same events as pwa/js/sessions-store.js; a reconnect snapshot is a baseline, not activity.
    public void Observe(string machine, Session next, bool snapshot = false)
    {
        var key = KeyOf(machine, next.Id);
        var at = next.UpdatedAt;
        if (activity.TryGetValue(key, out var was))
        {
            var prev = was.Session;
            var mattered = prev.Status != next.Status || prev.Question?.Id != next.Question?.Id
                || prev.Activity.UserMessage != next.Activity.UserMessage
                || prev.Activity.Turn != next.Activity.Turn || prev.Activity.TurnCount != next.Activity.TurnCount;
            if (snapshot || !mattered || at < was.At) { at = was.At; }
        }
        activity[key] = (next, at);
    }

    // Last updated first; ties by id, then machine, so the order is stable.
    static int Newer(OrderEntry a, OrderEntry b)
    {
        var t = b.Session.UpdatedAt.CompareTo(a.Session.UpdatedAt);
        return t != 0 ? t : Tie(a, b);
    }

    static int Tie(OrderEntry a, OrderEntry b)
    {
        var id = string.CompareOrdinal(a.Session.Id, b.Session.Id);
        return id != 0 ? id : string.CompareOrdinal(a.Machine, b.Machine);
    }

    // entries: every live session shown. nameOf(machine): a machine's name, for the Machine sort.
    // shows(machine): whether a machine is shown, for the Ended group. settled(machine): whether a
    // machine has sent its whole list. Its sessions are placed only then, all together, newest
    // first: a snapshot arrives one session at a time, and placing each as it came would put them
    // in reverse. Until then they show at the top, newest first. knownLive: the unfiltered known-live
    // rows for membership retention, independently of the rows shown and counted.
    public Arrangement Arrange(IReadOnlyList<OrderEntry> entries, Func<string, string?>? nameOf = null, Func<string, bool>? shows = null, Func<string, bool>? settled = null, IReadOnlyList<OrderEntry>? knownLive = null)
    {
        foreach (var e in entries) { Observe(e.Machine, e.Session, snapshot: settled?.Invoke(e.Machine) == false); }
        PlaceNew(entries.Where(e => settled?.Invoke(e.Machine) ?? true).ToList(), entries, knownLive ?? entries, settled);
        var placed = state.Pinned.Concat(state.Order).ToHashSet(StringComparer.Ordinal);
        var unplaced = entries.Where(e => !placed.Contains(K(e.Key))).ToList();
        unplaced.Sort(Newer);
        pending = unplaced.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var k in unplaced.Select(e => K(e.Key)).Concat(state.Pinned).Concat(state.Order)) { rank.TryAdd(k, rank.Count); }
        int Yours(OrderEntry a, OrderEntry b) => rank[K(a.Key)].CompareTo(rank[K(b.Key)]);
        int Recent(OrderEntry a, OrderEntry b)
        {
            var t = activity[b.Key].At.CompareTo(activity[a.Key].At);
            return t != 0 ? t : Tie(a, b);
        }
        Comparison<OrderEntry> by = Sort switch
        {
            SessionSort.Recent => Recent,
            SessionSort.Machine => (a, b) =>
            {
                var n = string.Compare(nameOf?.Invoke(a.Machine) ?? "", nameOf?.Invoke(b.Machine) ?? "", StringComparison.CurrentCultureIgnoreCase);
                if (n != 0) { return n; }
                var m = string.CompareOrdinal(a.Machine, b.Machine);
                return m != 0 ? m : Yours(a, b);
            },
            _ => Yours,
        };
        var pins = state.Pinned.ToHashSet(StringComparer.Ordinal);
        var pinned = entries.Where(e => pins.Contains(K(e.Key))).ToList();
        var rest = entries.Where(e => !pins.Contains(K(e.Key))).ToList();
        pinned.Sort(by);
        rest.Sort(by);
        shownPinned = pinned.Select(e => e.Key).ToList();
        shownSessions = rest.Select(e => e.Key).ToList();
        var live = entries.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var gone = ended.Where(e => (shows?.Invoke(e.Machine) ?? true) && !live.Contains(e.Key)).ToList();
        return new Arrangement(pinned, rest, gone);
    }

    // Sessions never placed go to the top of the unpinned rows, once; a session seen for the
    // first time starts read. all: every session shown, which the trim never forgets.
    void PlaceNew(IReadOnlyList<OrderEntry> entries, IReadOnlyList<OrderEntry> all, IReadOnlyList<OrderEntry> liveEntries, Func<string, bool>? settled)
    {
        var changed = false;
        foreach (var e in entries.Where(e => K(e.Key) != e.Key)) { changed |= Adopt(e.Key, K(e.Key)); }
        var placed = state.Pinned.Concat(state.Order).ToHashSet(StringComparer.Ordinal);
        var fresh = entries.Where(e => !placed.Contains(K(e.Key))).ToList();
        fresh.Sort(Newer);
        var clean = !Dirty;
        changed = Groups.Remember(liveEntries, settled) || fresh.Count > 0 || changed;
        if (clean && Dirty) { Dirtied?.Invoke(); }
        state.Order.InsertRange(0, fresh.Select(e => K(e.Key)).Distinct(StringComparer.Ordinal));
        foreach (var e in all)
        {
            if (state.SeenTurns.TryAdd(e.Key, e.Session.Activity?.ResponseTurn)) { changed = true; }
        }
        if (state.Order.Count + state.Pinned.Count > MaxKeys)
        {
            var live = all.Select(e => K(e.Key)).ToHashSet(StringComparer.Ordinal);
            for (var i = state.Order.Count - 1; i >= 0 && state.Order.Count + state.Pinned.Count > MaxKeys; i--)
            {
                if (live.Contains(state.Order[i])) { continue; }
                state.SeenTurns.Remove(state.Order[i]);
                state.Order.RemoveAt(i);
            }
        }
        if (changed) { Save(); }
    }

    // A session seen holding a role: the row it had becomes the role's, once, if the role has none (its first holder
    // seen here). A role that has a row keeps it, and the session's own goes. A row that roamed brings its register to the
    // role's key (#8199), so another device listing the session as the role draws its place and pin without a further edit.
    static bool Live(JsonNode? r) => r is JsonObject o && o["tombstone"]?.GetValueKind() != JsonValueKind.True;

    bool Adopt(string own, string role)
    {
        var had = state.Pinned.Contains(role) || state.Order.Contains(role);
        var changed = false;
        var (i, j) = (state.Pinned.IndexOf(own), state.Order.IndexOf(own));
        if (i >= 0 || j >= 0)
        {
            if (had) { Drop(own); } else if (i >= 0) { state.Pinned[i] = role; } else { state.Order[j] = role; }
            // A role register already held, drawn or staged from another device, is the role's own: it is not projected over.
            var rows = All()["rows"];
            if (!had && Live(rows?[own]) && !Live(rows?[role])) { Project(role); }
            changed = true;
        }
        return Groups.Adopt(own, role, had) || changed;
    }

    List<string>? GroupOf(string key) => shownPinned.Contains(key, StringComparer.Ordinal) ? shownPinned
        : shownSessions.Contains(key, StringComparer.Ordinal) ? shownSessions.Where(k => Groups.GroupOf(k) == Groups.GroupOf(key)).ToList() : null;

    // Whether a row on screen can move by one (-1 up, 1 down): within its group, or at the group's
    // edge across it (Crossing); not a row its machine hasn't finished sending, nor past one.
    public bool CanMove(string key, int delta)
    {
        if (Sort != SessionSort.Yours || GroupOf(key) is not { } g || pending.Contains(key)) { return false; }
        var i = g.IndexOf(key) + delta;
        if (i >= 0 && i < g.Count) { return !pending.Contains(g[i]); }
        return Crossing(key, delta) is not null;
    }

    // Moves a row past its neighbour on screen, or across its group's edge. Rows remembered for
    // sessions not shown keep their places relative to each other.
    public bool Move(string key, int delta)
    {
        if (!CanMove(key, delta)) { return false; }
        var g = GroupOf(key)!;
        var i = g.IndexOf(key) + delta;
        if (i >= 0 && i < g.Count) { Insert(K(key), K(g[i]), delta > 0); return true; }
        var (id, anchor, after) = Crossing(key, delta)!.Value;
        Groups.SetGroup(key, id);
        if (anchor is not null) { Insert(K(key), K(anchor), after); }
        return true;
    }

    // Where an unpinned row goes past the edge of its group: the sections run each group in turn,
    // then Sessions (no group), and Pinned is never one of them. Down lands at the top of the next
    // open section, up at the foot of the previous one; a collapsed group is passed over. Null at
    // the first and last places, for a pinned row, or when the row it would land beside is pending.
    (string? Group, string? Anchor, bool After)? Crossing(string key, int delta)
    {
        if (IsPinned(key)) { return null; }
        var sections = Groups.Items.Select(g => (string?)g.Id).Append(null).ToList();
        for (var s = sections.IndexOf(Groups.GroupOf(key)) + delta; s >= 0 && s < sections.Count; s += delta)
        {
            var id = sections[s];
            if (id is not null && IsGroupCollapsed(id)) { continue; }
            var members = shownSessions.Where(k => Groups.GroupOf(k) == id).ToList();
            if (members.Count == 0) { return (id, null, false); }
            var anchor = delta > 0 ? members[0] : members[^1];
            return pending.Contains(anchor) ? null : (id, anchor, delta < 0);
        }
        return null;
    }

    // A drag: the row goes before (or after) the target row, and into the target's group, so a
    // row dragged among the pinned ones is pinned.
    public bool Place(string key, string target, bool after)
    {
        if (Sort != SessionSort.Yours || key == target || GroupOf(key) is null || GroupOf(target) is null || pending.Contains(key) || pending.Contains(target)) { return false; }
        if (!IsPinned(key) && !IsPinned(target) && Groups.GroupOf(key) != Groups.GroupOf(target)) { return false; }
        Insert(K(key), K(target), after);
        return true;
    }

    void Insert(string key, string target, bool after)
    {
        Drop(key);
        var list = state.Pinned.Contains(target, StringComparer.Ordinal) ? state.Pinned : state.Order;
        var at = list.IndexOf(target);
        list.Insert(at < 0 ? list.Count : after ? at + 1 : at, key);
        Project(key);
        Save();
    }

    void Drop(string key)
    {
        state.Pinned.Remove(key);
        state.Order.Remove(key);
    }

    // A pinned row goes to the foot of the pinned ones, nearest where it was; an unpinned one to
    // the top of the rest.
    public void SetPinned(string key, bool pinned)
    {
        if (IsPinned(key) == pinned) { return; }
        key = K(key);
        Drop(key);
        if (pinned) { state.Pinned.Add(key); } else { state.Order.Insert(0, key); }
        Project(key);
        Save();
    }

    public bool Unread(string key, string? responseTurn) =>
        !string.IsNullOrEmpty(responseTurn) && state.SeenTurns.TryGetValue(key, out var seen) && responseTurn != seen;

    // The row is open on screen: what it shows now has been seen. Kept with the next save, or by
    // Flush: an open card's every update would otherwise rewrite the file on the UI thread.
    public void MarkSeen(string key, string? responseTurn)
    {
        if (string.IsNullOrEmpty(responseTurn) || (state.SeenTurns.TryGetValue(key, out var seen) && seen == responseTurn)) { return; }
        state.SeenTurns[key] = responseTurn;
        var clean = !Dirty;
        seenDirty = true;
        if (clean) { Dirtied?.Invoke(); }
    }

    // Writes seen turns and exact group listing times: every few seconds and when the app quits.
    public void Flush()
    {
        if (seenDirty || Groups.ListingDirty) { Save(); }
    }

    // A Flush has something to write (#7700: the sweep is due for it).
    public bool Dirty => seenDirty || Groups.ListingDirty;

    // It became Dirty: a Flush is due within the sweep's five seconds.
    public event Action? Dirtied;

    // When each ended session ended: its "ended 3m ago" moves on with the clock.
    public IEnumerable<DateTimeOffset> EndedTimes => ended.Select(e => e.EndedAt);

    // A session a host removed has ended.
    public void Ended(string machine, Session session)
    {
        var key = KeyOf(machine, session.Id);
        activity.Remove(key);
        Drop(key);
        state.SeenTurns.Remove(key);
        Save();
        ended = [new EndedSession(machine, session, time.GetUtcNow()), .. ended.Where(e => e.Key != key)];
        if (ended.Count > MaxEnded) { ended.RemoveRange(MaxEnded, ended.Count - MaxEnded); }
    }

    // A machine's complete list: rows remembered for its sessions that aren't in it ended while
    // the app wasn't looking, and are forgotten.
    public void Synced(string machine, IReadOnlySet<string> liveIds)
    {
        var prefix = KeyOf(machine, "");
        bool Gone(string k) => k.StartsWith(prefix, StringComparison.Ordinal) && !liveIds.Contains(k[prefix.Length..]);
        foreach (var k in activity.Keys.Where(Gone).ToList()) { activity.Remove(k); }
        var changed = state.Order.RemoveAll(Gone) + state.Pinned.RemoveAll(Gone) > 0;
        foreach (var k in state.SeenTurns.Keys.Where(Gone).ToList()) { state.SeenTurns.Remove(k); changed = true; }
        if (changed) { Save(); }
    }

    void Save()
    {
        seenDirty = false;
        Groups.Saved();
        // A deleted group takes its collapse with it; one set aside with its account (UseAccount) keeps it.
        state.CollapsedGroups.RemoveAll(id => Groups.Items.All(g => g.Id != id)
            && !(state.Accounts ?? []).Values.Any(s => s.GroupRecords?.Groups is { } gs && gs.TryGetValue(id, out var r) && r is { Tombstone: false }));
        if (ownEdit) { ownEdit = false; OwnEdited?.Invoke(); }
        // A failed read left fallback state, not the person's saved order. Never overwrite it.
        if (Failure == SessionOrderFailure.LoadFailed || path is null) { return; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(state, Json));
            Failure = SessionOrderFailure.None;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An order that can't be kept would be lost at the next start, so the list says Most
            // recent rather than pretend. Recovery enables Your order without selecting it.
            state.Sort = SessionSort.Recent;
            Failure = SessionOrderFailure.SaveFailed;
        }
    }
}
