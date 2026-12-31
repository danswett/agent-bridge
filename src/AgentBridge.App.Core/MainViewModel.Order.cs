using System.Collections.ObjectModel;

namespace AgentBridge.App.Core;

// The cards' order (#164, ui.md §6.1): the person's, kept on this device by SessionOrder. Rows
// move only when the person moves them, never on an upsert; pinned rows sit above the rest; the
// sessions a host removed fold into Ended · N. Kept apart from the rest of MainViewModel, whose
// markup #180 rewrites.
public sealed partial class MainViewModel
{
    public static IReadOnlyList<string> SortChoices { get; } = ["Your order", "Most recent", "Machine"];

    public SessionOrder Order { get; }
    public IReadOnlyList<SessionGroup> Groups => Order.Groups.Items;
    public IReadOnlyDictionary<string, int> GroupCounts => Order.Groups.Counts();

    // Headers with no row after them (the list ends in empty or folded groups): the list's end carries them.
    public ObservableCollection<GroupHeader> TrailingGroupHeaders { get; } = [];
    public bool HasTrailingGroupHeaders => TrailingGroupHeaders.Count > 0;

    public void SetGroupCollapsed(string id, bool collapsed)
    {
        if (!HasGroup(id)) { return; }
        Order.SetGroupCollapsed(id, collapsed);
        Refold();
    }

    bool HasGroup(string id) => Order.Groups.Items.Any(g => g.Id == id);

    // A group folded or unfolded, or the open session in a folded one changing: rows come and go, and Most recent's holds stand.
    void Refold() => Rearrange(chosen: Order.Sort != SessionSort.Recent);

    public string CreateGroup(string name)
    {
        var id = Order.Groups.Create(name);
        Rearrange(chosen: true);
        return id;
    }

    // A header an account switch left drawn names a group the new account's order lacks: nothing to rename.
    public void RenameGroup(string id, string name)
    {
        if (!HasGroup(id)) { return; }
        Order.Groups.Rename(id, name);
        Rearrange(chosen: true);
    }
    public void DeleteGroup(string id) { Order.Groups.Delete(id); Rearrange(chosen: true); }
    public void MoveToGroup(SessionCardViewModel card, string id) { Order.Groups.SetGroup(KeyOf(card), id); Rearrange(chosen: true); }
    public void RemoveFromGroup(SessionCardViewModel card) { Order.Groups.SetGroup(KeyOf(card), null); Rearrange(chosen: true); }

    // Why a group can't take this name, in words for a dialog; null when it can. except: the group being renamed.
    public string? GroupNameProblem(string name, string? except = null)
    {
        if (except is not null && !HasGroup(except)) { return "This group no longer exists."; }
        try { Order.Groups.ValidateName(name, except); return null; }
        catch (ArgumentException e) { return e.Message; }
    }

    // The header's Delete group (G6): its rows return to Sessions, pins kept, and the first of them takes focus; with none, the
    // next visible header or row, else the one before, else New. Says what happened.
    public string DeleteGroupAndFocus(string id)
    {
        var group = Groups.FirstOrDefault(g => g.Id == id);
        if (group is null) { return ""; }
        List<(string? Header, SessionCardViewModel? Row)> targets = [];
        foreach (var card in Sessions)
        {
            foreach (var h in card.GroupHeaders) { targets.Add((h.Id, null)); }
            targets.Add((null, card));
        }
        foreach (var h in TrailingGroupHeaders) { targets.Add((h.Id, null)); }
        var at = targets.FindIndex(t => t.Header == id);
        var adjacent = at >= 0 && at + 1 < targets.Count ? targets[at + 1]
            : at > 0 ? targets[at - 1] : targets.FirstOrDefault(t => t.Header != id);
        var members = Moving(id);
        DeleteGroup(id);
        if (Sessions.FirstOrDefault(members.Contains) is { } moved) { FocusRow(moved); }
        else if (adjacent.Header is { } header) { FocusHeader(header, ""); }
        else if (adjacent.Row is { } row) { FocusRow(row); }
        else { WantsNewFocus = true; }
        var name = group.Name;
        return members.Count == 0 ? $"{name} deleted" : $"{name} deleted. {members.Count} {(members.Count == 1 ? "session" : "sessions")} moved to Sessions";
    }

    // What Delete group asks first (#6852): nothing when no row would move, so an empty group goes at once.
    public string? DeleteGroupQuestion(string id)
    {
        if (Groups.FirstOrDefault(g => g.Id == id) is not { } group) { return null; }
        var n = Moving(id).Count;
        return n == 0 ? null : $"Delete {group.Name}? Its {n} {(n == 1 ? "session moves" : "sessions move")} to Sessions; none end.";
    }

    // The rows a delete moves to Sessions: the group's members that aren't pinned, whatever the filter shows.
    HashSet<SessionCardViewModel> Moving(string id) =>
        byId.Values.Where(c => Order.Groups.GroupOf(KeyOf(c)) == id && !Order.IsPinned(KeyOf(c))).ToHashSet();

    SessionCardViewModel? rowFocus;
    bool wantsNewFocus;
    public bool WantsNewFocus { get => wantsNewFocus; private set => Set(ref wantsNewFocus, value); }
    public void NewTookFocus() => WantsNewFocus = false;
    public void FocusNewOrSort(bool newVisible, Func<bool> focusNew, Func<bool> focusSort)
    {
        if (WantsNewFocus && ((newVisible && focusNew()) || focusSort())) { NewTookFocus(); }
    }
    // Unlike a row-level flag alone, the page can realize this target even when it was folded away.
    public SessionCardViewModel? RowFocusRow => rowFocus;

    void FocusRow(SessionCardViewModel card)
    {
        ClearRowFocus();
        rowFocus = card;
        card.WantsRowFocus = true;
        Raise(nameof(RowFocusRow));
    }

    void ClearRowFocus()
    {
        if (rowFocus is not { } card) { return; }
        rowFocus = null;
        card.WantsRowFocus = false;
        Raise(nameof(RowFocusRow));
    }

    // A header to take keyboard focus and what it is to say (G6): until the person next changes the list or moves focus off it. Once
    // taken, it is held with nothing to say, so a header drawn again by an update takes it back.
    (string Id, string Say)? headerFocus;
    bool focusing;

    internal void FocusHeader(string id, string say)
    {
        headerFocus = (id, say);
        focusing = true;
        try { Refold(); } finally { focusing = false; }
        Raise(nameof(HeaderFocusRow));
    }

    // The row whose header is to take focus: the list draws it, if far off, so the header can.
    public SessionCardViewModel? HeaderFocusRow => headerFocus is { } f ? Sessions.FirstOrDefault(c => c.GroupHeaders.Any(h => h.Id == f.Id)) : null;

    internal bool HeaderFocusRequested(string id) => headerFocus?.Id == id;

    public string? HeaderTookFocus(string id)
    {
        if (headerFocus is not { } focus || focus.Id != id) { return null; }
        headerFocus = (id, "");
        return focus.Say;
    }

    public void HeaderLostFocus(string id) { if (headerFocus?.Id == id) { headerFocus = null; } }

    // A row the person moved, pinned or unpinned that is now folded away in a collapsed group: its header takes the focus the row
    // asked for and says what happened. Whether the row is still listed.
    internal bool Refocus(SessionCardViewModel card, string say)
    {
        if (Sessions.Contains(card)) { return true; }
        var wanted = card.WantsRowFocus;
        // A hidden row must not take focus later when its group is expanded.
        card.WantsRowFocus = false;
        if (wanted && Order.Groups.GroupOf(KeyOf(card)) is { } id) { FocusHeader(id, say); }
        return false;
    }

    // Needs you's filter (G6, ui.md Groups "Filters open"): only rows that need you, and a collapsed group holding one shows it
    // open without changing its kept collapse. A row shown stays until the filter is off, so answering it doesn't pull it away.
    bool needsYouFilter;
    readonly HashSet<string> filterShown = new(StringComparer.Ordinal);

    public bool NeedsYouFilter
    {
        get => needsYouFilter;
        set
        {
            if (needsYouFilter == value) { return; }
            needsYouFilter = value;
            filterShown.Clear();
            headerFocus = null;
            var row = focusedRow;
            Raise();
            Refold();
            // The ended rows' clocks count only while shown (SweepChange): the timer is re-armed for them.
            Due();
            // The focused row folds away with its group: the group's header takes focus.
            if (row is not null && byId.ContainsValue(row) && !Sessions.Contains(row) && Order.Groups.GroupOf(KeyOf(row)) is { } id) { FocusHeader(id, ""); }
        }
    }

    bool Kept(SessionCardViewModel c)
    {
        if (!needsYouFilter) { return true; }
        var key = KeyOf(c);
        if (c.Session.Question is not null && owner.TryGetValue(c, out var m) && m.Current) { filterShown.Add(key); }
        return filterShown.Contains(key);
    }

    public bool CanSort(int index) => index >= 0 && index < SortChoices.Count
        && (index != (int)SessionSort.Yours || Order.Usable);

    // The sort the picker was last told of: a failed save anywhere (a pin, a drop, a host's list)
    // turns the list to Most recent, and the next arrangement says so.
    SessionSort toldSort;

    // The sort menu's choice: Your order, Most recent, Machine. Where the order can't be kept,
    // it reads Most recent whatever was picked.
    public int SortIndex
    {
        get => (int)Order.Sort;
        set
        {
            if (!CanSort(value)) { return; }
            Order.Sort = (SessionSort)value;
            Rearrange(chosen: true);
            toldSort = Order.Sort;
            Raise();
        }
    }

    // Sessions a host removed while the app was running, the most recently ended first.
    public ObservableCollection<EndedRow> Ended { get; } = [];
    public bool HasEnded => Ended.Count > 0;
    public string EndedHeader => $"Ended · {Ended.Count}";

    public string KeyOf(SessionCardViewModel card) => keys.TryGetValue(card, out var key) ? key : CardKey(Machine.LocalKey, card.Id);

    // Each owned card's key, made once: the list asks for it of every row on each arrangement (#6831).
    readonly Dictionary<SessionCardViewModel, string> keys = [];

    // An update to a row already listed that changes nothing the list is arranged by leaves the rest
    // alone: arranging walked every row on each update, on the UI thread, which hung it with
    // hundreds of busy sessions (#6831). Only in Your order, where nothing a host sends moves a row,
    // with its machine's list read and Needs you's filter off; not when its question (what a
    // collapsed group and its header show) or its unread dot changed, nor when what the list last
    // drew is out of date (a header's focus, the open row, a move held while someone typed).
    bool Unmoved(Machine m, SessionCardViewModel card, AgentBridge.Protocol.Session was)
    {
        if (Order.Sort != SessionSort.Yours || Order.Sort != toldSort || !Live(m) || needsYouFilter || WantsNewFocus
            || drawn != (headerFocus, open, false) || was.Question?.Id != card.Session.Question?.Id) { return false; }
        var key = KeyOf(card);
        if (card == open) { Order.MarkSeen(key, card.Session.Activity?.ResponseTurn); }
        return Order.Unread(key, card.Session.Activity?.ResponseTurn) == card.Unread;
    }

    // What the last arrangement drew from: a header's focus, the open row, and whether a move was held.
    ((string Id, string Say)? Focus, SessionCardViewModel? Open, bool HeldBack)? drawn;

    // Updates that do move rows are arranged once the events already raised have been handled: a
    // burst of them arranges the list once.
    bool rearrangeSoon;

    void RearrangeSoon()
    {
        if (rearrangeSoon) { return; }
        rearrangeSoon = true;
        AfterEvents(() =>
        {
            rearrangeSoon = false;
            Rearrange();
        });
    }

    // Not in a folded group: its neighbours there are not listed, and a move would step over rows nobody sees.
    public bool CanMove(SessionCardViewModel card, int delta) => !Folded(card) && Order.CanMove(KeyOf(card), delta);

    // The sessions holding a role's seat (Fleet's seat read): each is listed in its role's place, a successor in its
    // predecessor's (role-ids.md, R9).
    internal void SetRoleHolders(IReadOnlyDictionary<string, string> holders)
    {
        if (Order.SetHolders(holders)) { Rearrange(); }
    }

    public bool Move(SessionCardViewModel card, int delta)
    {
        if (!CanMove(card, delta) || !Order.Move(KeyOf(card), delta)) { return false; }
        Rearrange(chosen: true);
        return true;
    }

    public void SetPinned(SessionCardViewModel card, bool pinned)
    {
        Order.SetPinned(KeyOf(card), pinned);
        Rearrange(chosen: true);
    }

    // A drag: the card with key `dragged` goes before or after `target`.
    public bool Place(string dragged, SessionCardViewModel target, bool after)
    {
        if (Folded(target) || !Order.Place(dragged, KeyOf(target), after)) { return false; }
        // The dragged card keeps focus, as after a keyboard or menu move, so the next Alt+Up/Down moves it.
        if (byId.TryGetValue(dragged, out var moved)) { moved.WantsRowFocus = true; }
        Rearrange(chosen: true);
        return true;
    }

    // Most recent's batches (#1858): activity moves rows together, five seconds apart at most, and
    // not while the person points at the list, has focus in it (Needs you is its header), or types.
    RecentBatch? recent;
    DateTimeOffset? recentDue;
    readonly HashSet<ListHold> holds = [];
    SessionCardViewModel? focusedRow;
    bool releasing;

    bool Held => releasing || holds.Count > 0 || Sessions.Any(c => c.Editing);

    // Runs an action once the events already raised have been handled (the view gives its queue).
    public Action<Action> AfterEvents { get; set; } = then => then();

    // The pointer is over the list, or focus is in it, on this row if on one (the view's calls).
    public void Hold(ListHold kind, bool on, SessionCardViewModel? row = null)
    {
        if (kind == ListHold.Focus) { focusedRow = row; }
        if (!(on ? holds.Add(kind) : holds.Remove(kind))) { return; }
        if (!on) { Release(); }
    }

    // The last hold to end applies what waited, once five seconds have passed since the last batch.
    // Not at once: passing from one text box to the next ends a hold before the next one begins, so
    // the list stays held until the events that follow have run, and is then asked again.
    void Release()
    {
        if (releasing) { return; }
        releasing = true;
        AfterEvents(() =>
        {
            releasing = false;
            if (Order.Sort == SessionSort.Recent && !Held) { Rearrange(); }
            roaming?.Release();
        });
    }

    void Hook(SessionCardViewModel card)
    {
        card.Row = new RowActions(this, card);
        // Its question asked, answered or rebuilt for new capabilities (Settings too): the lane follows.
        card.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionCardViewModel.WantsRowFocus) && card == rowFocus && !card.WantsRowFocus) { ClearRowFocus(); }
            if (e.PropertyName == nameof(SessionCardViewModel.Question) && owner.ContainsKey(card)) { SyncNeedsYou(); }
            if (e.PropertyName == nameof(SessionCardViewModel.Editing) && !card.Editing && owner.ContainsKey(card)) { Release(); }
        };
    }

    // Every second, from Tick: what waited for its five seconds moves.
    void ReleaseRecent()
    {
        if (recentDue is { } due && Time.GetUtcNow() >= due) { Rearrange(); }
    }

    // The cards shown, in order, with the group headers, the dots and the Ended group. Rows move
    // only when the arrangement says so, and an update never moves one while someone types in any
    // card: moving it then would take the words from under their fingers (in Most recent, where
    // updates move rows). chosen: the person moved, pinned, grouped or sorted, which moves rows anyway.
    void Rearrange(bool chosen = false)
    {
        if (chosen) { ClearRowFocus(); WantsNewFocus = false; }
        if (chosen && !focusing) { headerFocus = null; }
        var sort = Order.Sort;
        // In Most recent the batches decide what moves while someone types: a row that arrives still does.
        recent ??= new RecentBatch(Time);
        var a = recent.Arrange(Arranged(), sort, Held, fresh: chosen);
        recentDue = recent.Wait is { } wait ? Time.GetUtcNow() + wait : null;
        if (recentDue is not null) { Due(); }
        var (want, waiting) = Sectioned(a);
        if (want.Count > 0 || Groups.Count > 0) { WantsNewFocus = false; }
        if (rowFocus is { } target && !want.Contains(target)) { ClearRowFocus(); }
        var hold = !chosen && sort != SessionSort.Recent && Sessions.Any(c => c.Editing);
        var heldBack = false;
        foreach (var gone in Sessions.Except(want).ToList()) { Sessions.Remove(gone); }
        for (var i = 0; i < want.Count; i++)
        {
            var c = want[i];
            var at = Sessions.IndexOf(c);
            if (at < 0) { Sessions.Insert(Math.Min(i, Sessions.Count), c); }
            else if (at != i && !hold) { Sessions.Move(at, i); }
            else if (at != i) { heldBack = true; }
        }
        drawn = (headerFocus, open, heldBack);
        var pins = a.Pinned.Select(e => byId[e.Key]).ToHashSet();
        foreach (var c in want)
        {
            var key = KeyOf(c);
            // A row that moves keeps focus, as after a keyboard or menu move.
            if (recent.Moved.Contains(key) && c == focusedRow) { c.WantsRowFocus = true; }
            c.Pinned = pins.Contains(c);
            // The row open in the session pane sees its news as it comes (ui.md §6.1, Unread).
            if (c == open) { Order.MarkSeen(key, c.Session.Activity?.ResponseTurn); }
            c.Unread = Order.Unread(key, c.Session.Activity?.ResponseTurn);
        }
        // Headings by the order on screen, which a held update leaves as it was. "Sessions" names the rows in no group, once
        // anything is pinned or any group exists.
        bool pinnedSeen = false, restSeen = false;
        var sectioned = pins.Count > 0 || Groups.Count > 0;
        // Group headers too, so each shows exactly once: a row takes every header still waiting up to its own group's, a row in
        // no group takes the rest, and what no row takes goes to the list's end.
        foreach (var c in Sessions)
        {
            var group = Order.Groups.GroupOf(KeyOf(c));
            var take = c.Pinned ? 0 : group is null ? waiting.Count : waiting.FindIndex(h => h.Id == group) + 1;
            c.GroupHeaders = waiting.GetRange(0, take);
            waiting.RemoveRange(0, take);
            var ungrouped = !c.Pinned && group is null;
            c.GroupHeader = !sectioned ? null
                : c.Pinned ? (pinnedSeen ? null : "Pinned")
                : ungrouped && !restSeen ? "Sessions" : null;
            if (c.Pinned) { pinnedSeen = true; } else if (ungrouped) { restSeen = true; }
        }
        if (!TrailingGroupHeaders.SequenceEqual(waiting))
        {
            TrailingGroupHeaders.Clear();
            foreach (var h in waiting) { TrailingGroupHeaders.Add(h); }
            Raise(nameof(HasTrailingGroupHeaders));
        }
        SyncEnded(needsYouFilter ? [] : a.Ended);
        Raise(nameof(Groups));
        Raise(nameof(GroupCounts));
        Raise(nameof(Empty));
        // Saving failed (the file can't be written), here or in the change before: the list is Most
        // recent now, and says so.
        if (Order.Sort != toldSort)
        {
            toldSort = Order.Sort;
            Raise(nameof(SortIndex));
        }
        if (Order.Sort != sort) { Rearrange(chosen); }
    }
    // Pinned, then each group's rows, then the rows in no group (ui.md Groups). A collapsed group lists only the rows that need you and
    // the session that is open. With them, every group's header in order, for Rearrange to set over the rows. Under Needs you's
    // filter, only the rows it keeps, and only the groups holding one, shown open.
    (List<SessionCardViewModel> Rows, List<GroupHeader> Headers) Sectioned(Arrangement a)
    {
        var rows = a.Pinned.Select(e => byId[e.Key]).Where(Kept).ToList();
        var rest = a.Sessions.Select(e => byId[e.Key]).ToList();
        var headers = new List<GroupHeader>();
        foreach (var g in Order.Groups.Items)
        {
            var members = rest.Where(c => Order.Groups.GroupOf(KeyOf(c)) == g.Id).ToList();
            var folded = Order.IsGroupCollapsed(g.Id);
            var needs = members.Count(c => c.Session.Question is not null);
            var unread = members.Any(c => c != open && Order.Unread(KeyOf(c), c.Session.Activity?.ResponseTurn));
            var focus = headerFocus is { } f && f.Id == g.Id ? f.Say : null;
            var actions = new GroupActions(this, g.Id);
            if (needsYouFilter)
            {
                var kept = members.Where(Kept).ToList();
                if (kept.Count == 0) { continue; }
                // Shown open, and its press does nothing: the kept collapse is the person's, for when the filter is off.
                headers.Add(new GroupHeader(g.Id, g.Name, kept.Count, needs, true, null, unread, actions) { Focus = focus });
                rows.AddRange(kept);
                continue;
            }
            headers.Add(new GroupHeader(g.Id, g.Name, members.Count, needs, !folded, ShowGroup, unread, actions) { Focus = focus });
            rows.AddRange(members.Where(c => !folded || c.Session.Question is not null || c == open));
        }
        rows.AddRange(rest.Where(c => Order.Groups.GroupOf(KeyOf(c)) is null && Kept(c)));
        return (rows, headers);
    }

    // A header's press says whether the group is now to show its rows. The header is drawn again, so it keeps the focus it had.
    // A header drawn before an account switch can outlive its group while the list is held: its press does nothing.
    void ShowGroup(string id, bool show)
    {
        if (!HasGroup(id)) { return; }
        Order.SetGroupCollapsed(id, !show);
        FocusHeader(id, "");
    }

    void SyncEnded(IReadOnlyList<EndedSession> ended)
    {
        var now = Time.GetUtcNow();
        var several = machines.Count > 1;
        var rows = ended.Select(e => new EndedRow(e.Key, string.IsNullOrEmpty(e.Session.Title) ? "Untitled session" : e.Session.Title,
            string.Join(" · ", new[] { several ? MachineOf(e.Machine)?.Name : null, $"ended {Words.Ago(e.EndedAt, now)}" }.Where(s => !string.IsNullOrEmpty(s))))).ToList();
        if (rows.SequenceEqual(Ended)) { return; }
        var had = Ended.Count;
        Ended.Clear();
        foreach (var r in rows) { Ended.Add(r); }
        if (had != Ended.Count)
        {
            Raise(nameof(HasEnded));
            Raise(nameof(EndedHeader));
        }
    }

    // A machine's sessions are placed once it has sent its whole list (SessionOrder.Arrange).
    Arrangement Arranged() => Order.Arrange(
        byId.Values.Where(Visible).Select(c => new OrderEntry(owner[c].Key, c.Session)).ToList(),
        nameOf: k => MachineOf(k)?.Name,
        shows: k => MachineOf(k) is { } m && Shows(m),
        settled: k => MachineOf(k)?.Host.Sessions.Complete != false,
        knownLive: byId.Values.Select(c => new OrderEntry(owner[c].Key, c.Session)).ToList());

    // "ended 3m ago" moves on with the clock; nothing ended shows under Needs you's filter.
    void RefreshEnded() => SyncEnded(needsYouFilter ? [] : Arranged().Ended);
}

public sealed record EndedRow(string Key, string Title, string Meta);

// What holds Most recent still while it lasts (#1858); typing is the card's Editing.
public enum ListHold { Pointer, Focus }

public sealed record GroupChoice(string Id, string Name, int Count, bool Current);

// What a card's menu, keyboard and drag do to its place in the list (#164).
public sealed class RowActions(MainViewModel main, SessionCardViewModel card)
{
    public string Key => main.KeyOf(card);
    public bool CanMoveUp => main.CanMove(card, -1);
    public bool CanMoveDown => main.CanMove(card, 1);
    public bool CanDrag => main.Order.Sort == SessionSort.Yours;
    public bool MoveUp(Action<string>? announce = null) => Move(-1, announce);
    public bool MoveDown(Action<string>? announce = null) => Move(1, announce);
    bool Move(int delta, Action<string>? announce)
    {
        var before = main.Groups.FirstOrDefault(g => g.Id == main.Order.Groups.GroupOf(Key));
        if (!main.Move(card, delta)) { return false; }
        var after = main.Groups.FirstOrDefault(g => g.Id == main.Order.Groups.GroupOf(Key));
        var said = before?.Id != after?.Id
            ? after is not null ? $"Moved to {after.Name}" : $"Removed from {before!.Name}"
            : delta < 0 ? "Moved up" : "Moved down";
        if (main.Refocus(card, said)) { announce?.Invoke(said); }
        return true;
    }
    // Whether the row is still listed: unpinned into a collapsed group, its header takes focus instead.
    public bool TogglePin()
    {
        main.SetPinned(card, !card.Pinned);
        return main.Order.IsPinned(Key) || main.Refocus(card, $"Unpinned into {main.Groups.FirstOrDefault(g => g.Id == main.Order.Groups.GroupOf(Key))?.Name}");
    }

    // The row menu's groups (G5b): every group with its count and whether this row is in it.
    public IReadOnlyList<GroupChoice> GroupChoices
    {
        get
        {
            var mine = main.Order.Groups.GroupOf(Key);
            var counts = main.GroupCounts;
            return [.. main.Groups.Select(g => new GroupChoice(g.Id, g.Name, counts.GetValueOrDefault(g.Id), g.Id == mine))];
        }
    }
    public bool InGroup => main.Order.Groups.GroupOf(Key) is not null;
    public bool CanRemoveFromGroup => InGroup;
    // Whether the row is still listed: moved into a collapsed group, its header takes the focus it asked for.
    public bool MoveToGroup(string id)
    {
        main.MoveToGroup(card, id);
        return main.Refocus(card, $"Moved to {main.Groups.FirstOrDefault(g => g.Id == id)?.Name}");
    }
    public void RemoveFromGroup() => main.RemoveFromGroup(card);
    // The order account a New group dialog opened under (SessionOrder.Account); NewGroupProblem and NewGroup take it back.
    public string? OrderAccount => main.Order.Account;
    // Why a new group can't be made with this name, in words for the dialog; null when it can.
    public string? NewGroupProblem(string name, string? account)
    {
        if (!main.AllCards.Contains(card)) { return "This session is no longer available."; }
        if (main.Order.Account != account) { return "The session list switched accounts; open New group again."; }
        return main.Groups.Count >= 32 ? "At most 32 groups can be kept." : main.GroupNameProblem(name);
    }
    // Makes the group and moves this session into it; throws ArgumentException for a name NewGroupProblem refuses.
    public string NewGroup(string name, string? account)
    {
        if (NewGroupProblem(name, account) is { } problem) { throw new ArgumentException(problem, nameof(name)); }
        var id = main.CreateGroup(name);
        main.MoveToGroup(card, id);
        return id;
    }
    public bool Drop(string dragged, bool after) => main.Place(dragged, card, after);
}
