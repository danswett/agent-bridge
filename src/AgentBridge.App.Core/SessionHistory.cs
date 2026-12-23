using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// Where a session's history stands (ui.md H5). Idle: nothing is loading and older turns may remain
// (or none has been asked for yet). StartReached: the host serves nothing older. NoHistory: this
// machine sends none (no capability, or `unavailable`). Gone: the machine no longer lists the session.
public enum HistoryLoad { Idle, Loading, Failed, NoHistory, StartReached, Gone }

// One session's history as the app holds it (docs/protocol/v1-history.md, H0-H6): the turns the
// host served, keyed by their stable id so a turn that arrives twice (a page, a newer page, the
// live exchange) is held once, and the cursor for the page before the oldest. Data only: no view
// reads it yet, and nothing here touches the UI thread, so a caller on any thread may use it. One
// load runs at a time; a call made while one runs does nothing.
public sealed class SessionHistory(HostConnection host, string sessionId)
{
    readonly object gate = new();
    readonly List<HistoryTurn> held = [];
    readonly Dictionary<string, Dictionary<string, long>> live = [];
    // Equality-only refs stay associated with a reply when a page gives its live slot a stored id.
    readonly Dictionary<string, Dictionary<string, string>> liveRefs = [];
    readonly Dictionary<string, Dictionary<string, (DateTimeOffset? At, string? Text)>> revisions = [];
    readonly HashSet<string> identified = [];
    long observed;
    // Pages read past turns already held after a stale cursor: the held turns are at most Kept, a page is
    // at least one turn, so this bounds a host that keeps answering with pages of the same turns.
    const int MaxRestartPages = HistoryLimits.Kept / HistoryLimits.DefaultTurns + 5;
    string? before;
    bool loadedNewest;
    // The host said "unavailable": it is not asked again. A machine only lacking the capability is asked again, since hello may not have listed it yet.
    bool unavailable;

    // Raised on the thread that finished a load or added a live turn, once the change is held.
    public event Action? Changed;

    public HistoryLoad State { get; private set; }
    // The turns held, oldest first.
    public IReadOnlyList<HistoryTurn> Turns { get { lock (gate) { return [.. held]; } } }
    // Whether an older page can be asked for: the newest has been read and its cursor says more.
    public bool HasOlder { get { lock (gate) { return loadedNewest && before is not null && State is not (HistoryLoad.NoHistory or HistoryLoad.Gone); } } }
    // Why the host has none, when it said (`unavailable`), as secondary text.
    public string? Reason { get; private set; }
    // How the start of the history reads once reached: "Start of session · date" or, when Limited, "Start of available history".
    public HistoryStart? Start { get; private set; }
    // Turns at the newest end were let go to stay within HistoryLimits.Kept; scrolling forward would need them again.
    public bool NewestDropped { get; private set; }
    // Turns at the oldest end were let go for a live or newest turn past HistoryLimits.Kept; nothing older is asked for after.
    public bool OldestDropped { get; private set; }
    // Whether a turn was read in part or not at all (a page's `partial`), for a line above it (H5).
    public bool AnyPartial { get { lock (gate) { return held.Any(t => t.Unreadable == true || t.Truncated == true); } } }

    // Opens the session: the newest page. Nothing is sent before the host's hello (its capabilities are not known
    // yet, so a later call, e.g. on the connection's Changed, asks), nor without the capability once hello is read.
    public async Task LoadNewestAsync(CancellationToken ct = default)
    {
        var atStart = State == HistoryLoad.StartReached;
        if (!Begin(newest: true)) { return; }
        await RunAsync(newest: true, ct, refresh: atStart);
    }

    // The page before the oldest turn held, the same call that retries a failed one: the first
    // page again while none has been read.
    public async Task LoadOlderAsync(CancellationToken ct = default)
    {
        if (!loadedNewest) { await LoadNewestAsync(ct); return; }
        if (!HasOlder && State != HistoryLoad.Failed) { return; }
        if (!Begin(newest: false)) { return; }
        await RunAsync(newest: false, ct);
    }

    // The live exchange's turn: held once whatever else has brought it. A turn already held stays
    // as it is (the live session says what is newer of it); a new one goes after every other,
    // never between (v1-history.md, Live turns and history 3). Returns whether it was new.
    public bool AddLive(HistoryTurn turn)
    {
        lock (gate)
        {
            if (held.Any(t => t.Id == turn.Id)) { return false; }
            held.Add(turn);
            TrimOldest();
        }
        Changed?.Invoke();
        return true;
    }

    internal HistoryPart? ReplyFor(string? id)
    {
        lock (gate) { return held.Find(t => t.Id == id)?.Parts.LastOrDefault(p => p.Kind == HistoryPartKind.Response && !string.IsNullOrEmpty(p.Text)); }
    }

    // A turn changed is a new record in its place, so its replies are read once for each (#7703 P8):
    // the card reads them for several properties on every update.
    internal string RepliesFor(string? id, string? reference = null, string? replyId = null)
    {
        lock (gate)
        {
            var parts = ReplyPartsFor(id, reference, replyId);
            return ReferenceEquals(parts, joinedOf) ? joined : joined = string.Join("\n\n", (joinedOf = parts).Select(p => p.Text));
        }
    }
    IReadOnlyList<HistoryPart>? joinedOf;
    string joined = "";

    // The turn's replies, each with when it was sent, so the live turn draws them apart (#4581).
    // A ref-only reply stops at the last part made under its ref: a page may store replies the live session has not reached.
    // An identified reply stops at its own part, which carries its id, whether or not a ref was kept for it (refs are kept only while a reply grows).
    internal IReadOnlyList<HistoryPart> ReplyPartsFor(string? id, string? reference = null, string? replyId = null)
    {
        lock (gate)
        {
            var turn = held.Find(t => t.Id == id);
            if (turn is null) { return []; }
            if (!ReferenceEquals(turn, repliesOf) || reference != repliesRef || replyId != repliesId)
            {
                var shown = turn.Parts.Where(p => p.Kind == HistoryPartKind.Response && !string.IsNullOrEmpty(p.Text)).ToList();
                var refs = string.IsNullOrEmpty(reference) || !string.IsNullOrEmpty(replyId) ? null : liveRefs.GetValueOrDefault(turn.Id);
                var cut = !string.IsNullOrEmpty(replyId) ? shown.FindLastIndex(p => p.Id == replyId)
                    : refs is null ? -1 : shown.FindLastIndex(p => refs.GetValueOrDefault(p.Id) == reference);
                var marked = !string.IsNullOrEmpty(replyId) || !string.IsNullOrEmpty(reference);
                // A ref or id no stored part holds says nothing of where the live reply is: the card shows the live words instead.
                replies = marked && cut < 0 ? [] : [.. shown.Take(cut < 0 ? shown.Count : cut + 1)];
                repliesOf = turn;
                repliesRef = reference;
                repliesId = replyId;
            }
            return replies;
        }
    }
    HistoryTurn? repliesOf;
    string? repliesRef;
    string? repliesId;
    IReadOnlyList<HistoryPart> replies = [];

    internal HistoryPrompt? PromptFor(string? id)
    {
        lock (gate) { return held.Find(t => t.Id == id)?.Prompt; }
    }

    internal bool HasAfter(string? id) { lock (gate) { return !string.IsNullOrEmpty(id) && held.Count > 0 && held[^1].Id != id; } }

    // Keep live words before a later snapshot replaces them. The prompt and reply can name
    // different turns when the person is queued behind a notification (#2144).
    internal void Observe(Session session)
    {
        var a = session.Activity;
        var changed = false;
        lock (gate)
        {
            // default is an unknown LOCAL time, never a sent time (HistoryDraw); only wire history supplies one.
            HistoryTurn Held(string id) => held.Find(t => t.Id == id) ?? new HistoryTurn { Id = id, At = default };
            void Keep(HistoryTurn turn, bool before = false)
            {
                var at = held.FindIndex(t => t.Id == turn.Id);
                if (at >= 0) { turn = turn with { Prompt = turn.Prompt ?? held[at].Prompt, Parts = turn.Parts.Count == 0 ? held[at].Parts : turn.Parts }; }
                if (at >= 0 && held[at] == turn with { Parts = held[at].Parts } && held[at].Parts.SequenceEqual(turn.Parts)) { return; }
                var replied = at < 0 || !held[at].Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => (p.Id, p.Text, p.Truncated))
                    .SequenceEqual(turn.Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => (p.Id, p.Text, p.Truncated)));
                if (replied)
                {
                    if (!live.TryGetValue(turn.Id, out var versions)) { live[turn.Id] = versions = []; }
                    foreach (var part in turn.Parts.Where(p => p.Kind == HistoryPartKind.Response))
                    {
                        if (at < 0 || !held[at].Parts.Any(p => p.Id == part.Id && p.Text == part.Text && p.Truncated == part.Truncated)) { versions[part.Id] = ++observed; }
                    }
                }
                if (at >= 0) { held[at] = turn; }
                else
                {
                    var index = before ? held.FindIndex(t => t.Id == a.Turn || t.Id == a.Notice?.Id) : held.Count;
                    held.Insert(index < 0 ? held.Count : index, turn);
                }
                PruneRevisions(turn);
                changed = true;
            }
            if (a.Notice is { } carried && held.All(t => t.Id != a.Turn)) { Keep(carried); }
            if (!string.IsNullOrEmpty(a.Turn))
            {
                var current = Held(a.Turn);
                current = current with { Kind = a.Kind ?? current.Kind };
                if (current.Prompt is null && !string.IsNullOrEmpty(a.UserMessage))
                {
                    current = current with { Prompt = new HistoryPrompt { Text = a.UserMessage, From = a.UserMessageFrom, Label = a.UserMessageLabel } };
                }
                Keep(current);
            }
            var voice = Attribution.MainVoiceOf(session);
            if (!string.IsNullOrEmpty(a.ResponseTurn) && !string.IsNullOrEmpty(voice.Response))
            {
                if (!string.IsNullOrEmpty(a.ResponseId)) { identified.Add(a.ResponseTurn); }
                var turn = Held(a.ResponseTurn);
                var parts = turn.Parts.ToList();
                var refs = liveRefs.GetValueOrDefault(turn.Id);
                var byRef = !string.IsNullOrEmpty(a.ResponseRef)
                    ? parts.FindIndex(p => refs?.GetValueOrDefault(p.Id) == a.ResponseRef && (string.IsNullOrEmpty(a.ResponseId) || p.Id.StartsWith($"{turn.Id}:live", StringComparison.Ordinal))) : -1;
                // #3649, #4245: a reply with no id may update only an id-less (live) last part that is the same reply (the same responseRef, or none: the legacy slot), or restate the words of a part a page stored; if the last
                // reply part has an id, it starts a new part and never rewrites that one. A reply's id, once it has one, takes over the live slot made under its ref.
                var lastReply = parts.FindLastIndex(p => p.Kind == HistoryPartKind.Response);
                var identifiedAt = !string.IsNullOrEmpty(a.ResponseId) ? parts.FindIndex(p => p.Kind == HistoryPartKind.Response && p.Id == a.ResponseId) : -1;
                var last = !string.IsNullOrEmpty(a.ResponseId) ? (identifiedAt >= 0 ? identifiedAt : byRef)
                    : byRef >= 0 ? byRef
                    : lastReply >= 0 && (parts[lastReply].Id.StartsWith($"{turn.Id}:live", StringComparison.Ordinal) ? SameReply(turn.Id, parts[lastReply].Id, a.ResponseRef)
                        : (string.IsNullOrEmpty(a.ResponseRef) || refs?.ContainsKey(parts[lastReply].Id) != true) && parts[lastReply].Text == voice.Response) ? lastReply : -1;
                var mutable = session.Agent == AgentKind.Codex && !string.IsNullOrEmpty(a.ResponseId);
                var items = revisions.GetValueOrDefault(a.ResponseTurn);
                var prior = items?.GetValueOrDefault(a.ResponseId ?? "") ?? default;
                var current = session.UpdatedAt == default || prior.At is not { } before || session.UpdatedAt >= before;
                var revised = current && prior.Text != voice.Response;
                var finished = mutable && (!current || voice.ResponseTruncated && last >= 0 && parts[last].Truncated != true)
                    || byRef >= 0 && parts[byRef].At != default && parts[byRef].Truncated != true && voice.ResponseTruncated
                    || !string.IsNullOrEmpty(a.ResponseId) && last >= 0 && parts[last].At != default && parts[last].Truncated != true && (!mutable || !revised);
                if (!finished && (last < 0 || parts[last].Text != voice.Response || (parts[last].Truncated == true) != voice.ResponseTruncated
                    || !string.IsNullOrEmpty(a.ResponseId) && parts[last].Id != a.ResponseId))
                {
                    var part = new HistoryPart
                    {
                        Id = a.ResponseId ?? (last >= 0 ? parts[last].Id : NextLiveId(turn.Id, parts)),
                        Kind = HistoryPartKind.Response, At = last < 0 ? default : parts[last].At,
                        Text = voice.Response, Truncated = voice.ResponseTruncated ? true : null,
                    };
                    if (last < 0) { parts.Add(part); } else { parts[last] = part; }
                    while (parts.Count(p => p.Kind == HistoryPartKind.Response) > HistoryLimits.TextsPerTurn)
                    {
                        parts.RemoveAt(parts.FindIndex(p => p.Kind == HistoryPartKind.Response));
                    }
                    Keep(turn with { Parts = parts }, before: true);
                }
                if (!finished && !string.IsNullOrEmpty(a.ResponseRef)
                    && (last >= 0 ? parts[last] : parts.LastOrDefault(p => p.Kind == HistoryPartKind.Response)) is { } latest)
                {
                    if (refs is null) { liveRefs[turn.Id] = refs = []; }
                    refs[latest.Id] = a.ResponseRef;
                    repliesOf = null;
                }
                if (mutable && current && (!voice.ResponseTruncated || !finished) && a.ResponseId is { } responseId)
                {
                    if (items is null) { revisions[a.ResponseTurn] = items = []; }
                    items[responseId] = (session.UpdatedAt == default ? prior.At : session.UpdatedAt, voice.Response);
                    PruneRevisions(Held(a.ResponseTurn));
                }
            }
            if (a.Notice is { } notice) { Keep(notice); }
            TrimOldest();
        }
        if (changed) { Changed?.Invoke(); }
    }

    // An id-less reply updates the last live part in place unless the host says, by a responseRef different from the one that part was made under, that it is
    // another reply (#4245). With no ref now, or none kept for the part (an older host), it is the one live slot, as it always was (#2667, #3649).
    bool SameReply(string turnId, string partId, string? reference) =>
        string.IsNullOrEmpty(reference) || !liveRefs.TryGetValue(turnId, out var refs) || !refs.TryGetValue(partId, out var held) || held == reference;

    void ForgetRefs(string turnId)
    {
        liveRefs.Remove(turnId);
        liveIds.Remove(turnId);
    }

    // Live ids are never reused within a turn: a page request in flight still holds a freed id's old reply.
    readonly Dictionary<string, int> liveIds = [];
    string NextLiveId(string turnId, List<HistoryPart> parts)
    {
        var n = liveIds.GetValueOrDefault(turnId);
        var id = n == 0 ? $"{turnId}:live" : $"{turnId}:live{n}";
        for (; parts.Any(p => p.Id == id); id = $"{turnId}:live{++n}") { }
        liveIds[turnId] = n + 1;
        return id;
    }
    // StartReached only rules out older pages: the newest page can still be read again for what the session has grown.
    bool Begin(bool newest)
    {
        var noCapability = false;
        lock (gate)
        {
            if (State is HistoryLoad.Loading or HistoryLoad.Gone || (State == HistoryLoad.StartReached && !newest) || (State == HistoryLoad.NoHistory && unavailable)) { return false; }
            if (host.Hello is null) { return false; }
            if (host.Can(HistoryProtocol.Capability)) { State = HistoryLoad.Loading; Reason = null; return true; }
            noCapability = State != HistoryLoad.NoHistory;
            State = HistoryLoad.NoHistory;
        }
        if (noCapability) { Changed?.Invoke(); }
        return false;
    }

    void Settle(HistoryLoad state, string? reason = null, bool unavailable = false)
    {
        lock (gate)
        {
            State = state;
            Reason = reason;
            this.unavailable = unavailable;
        }
        Changed?.Invoke();
    }

    // Keeps at most HistoryLimits.Kept turns by letting the oldest go (the live end is what is read). Their cursor
    // went with them, so nothing older is asked for after. Call with the gate held.
    void TrimOldest()
    {
        var over = held.Count - HistoryLimits.Kept;
        if (over <= 0) { return; }
        foreach (var turn in held.Take(over)) { live.Remove(turn.Id); identified.Remove(turn.Id); revisions.Remove(turn.Id); ForgetRefs(turn.Id); }
        held.RemoveRange(0, over);
        before = null;
        OldestDropped = true;
    }

    void PruneRevisions(HistoryTurn turn)
    {
        var kept = turn.Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => p.Id).ToHashSet();
        if (revisions.TryGetValue(turn.Id, out var items))
        {
            foreach (var id in items.Keys.Where(id => !kept.Contains(id)).ToArray()) { items.Remove(id); }
        }
        if (live.TryGetValue(turn.Id, out var versions))
        {
            foreach (var id in versions.Keys.Where(id => !kept.Contains(id)).ToArray()) { versions.Remove(id); }
        }
        if (liveRefs.TryGetValue(turn.Id, out var refs))
        {
            foreach (var id in refs.Keys.Where(id => !kept.Contains(id)).ToArray()) { refs.Remove(id); }
        }
    }

    async Task RunAsync(bool newest, CancellationToken ct, bool refresh = false)
    {
        Changed?.Invoke();
        try
        {
            var asked = newest ? null : before;
            var restarted = false;
            var pages = 0;
            while (true)
            {
                long started;
                HistoryTurn[] requested;
                lock (gate) { started = observed; requested = [.. held]; }
                var result = await host.ReadAsync<HistoryResult>(HistoryProtocol.Op, new HistoryRequest { Id = sessionId, Before = asked }, ct: ct);
                if (result.Missing == true) { Settle(HistoryLoad.Gone); return; }
                if (result.Unavailable is { } why) { Settle(HistoryLoad.NoHistory, why, unavailable: true); return; }
                if (result.Stale == true)
                {
                    // The cursor can't be continued from: keep what is held and read the newest page
                    // again, merged by id, once (a second answer like it is a failure, not a loop).
                    if (asked is null || restarted) { Settle(HistoryLoad.Failed); return; }
                    restarted = true;
                    asked = null;
                    continue;
                }
                if (result.Turns is null) { Settle(HistoryLoad.Failed); return; }

                var added = Merge(result, atNewestEnd: asked is null, started, requested);
                lock (gate)
                {
                    loadedNewest = true;
                    if (!refresh && !OldestDropped) { before = result.Before; }
                    if (!refresh && result.Before is null) { Start = result.Start; }
                }
                // A refresh from StartReached read only the newest end: the oldest turn is still held unless it was let go.
                if (refresh) { Settle(OldestDropped ? HistoryLoad.Idle : HistoryLoad.StartReached); return; }
                if (result.Before is null) { Settle(HistoryLoad.StartReached); return; }
                // After a restart the newest page's cursor leads back over turns already held: keep
                // reading until a page brings one that is not, so the call shows something older.
                if (restarted && added == 0 && ++pages < MaxRestartPages)
                {
                    asked = result.Before;
                    continue;
                }
                Settle(HistoryLoad.Idle);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Settle(HistoryLoad.Idle);
            throw;
        }
        catch (Exception e) when (e is HostErrorException or HostNotRunningException or IOException or TimeoutException or JsonException or OperationCanceledException)
        {
            // What is held stays (H5): the failure is the line above it, and Try again asks again.
            Settle(HistoryLoad.Failed);
        }
    }

    // Puts the page's turns among those held, each id once: a turn held is replaced where it is;
    // the rest go in the page's order, next to the turns of the page already held (v1-history.md
    // Live turns and history 3 to 6); time only places a run with no neighbour held. An older page that overfills the cap lets the newest go (H6).
    // Returns how many turns were new.
    int Merge(HistoryResult page, bool atNewestEnd, long started, HistoryTurn[] requested)
    {
        var added = 0;
        lock (gate)
        {
            var fresh = new List<HistoryTurn>();
            foreach (var turn in page.Turns!)
            {
                var at = held.FindIndex(t => t.Id == turn.Id);
                if (at >= 0)
                {
                    var prior = AdoptRefs(held[at], turn, requested.FirstOrDefault(t => t.Id == turn.Id));
                    var referenced = liveRefs.GetValueOrDefault(turn.Id)?.Count > 0;
                    var reply = turn.Parts.LastOrDefault(p => p.Kind == HistoryPartKind.Response && !string.IsNullOrEmpty(p.Text));
                    var retained = prior.Parts.LastOrDefault(p => p.Kind == HistoryPartKind.Response && !string.IsNullOrEmpty(p.Text));
                    var newer = live.GetValueOrDefault(turn.Id)?.Where(item => item.Value > started).Select(item => item.Key).ToHashSet();
                    var keep = retained is not null && (reply is null || newer is { Count: > 0 } && reply.Text != retained.Text);
                    held[at] = turn with
                    {
                        Prompt = turn.Prompt ?? prior.Prompt,
                        Parts = (identified.Contains(turn.Id) || referenced) && turn.Truncated != true && prior.Truncated != true
                            && turn.PartsMore is not > 0 && prior.PartsMore is not > 0 ? MergeReplies(prior.Parts, turn.Parts, keep, newer, liveRefs.GetValueOrDefault(turn.Id)?.Keys.ToHashSet())
                            : (identified.Contains(turn.Id) || referenced) && newer is { Count: > 0 } ? MergeReplies(prior.Parts.Where(p => newer.Contains(p.Id)).ToArray(), turn.Parts, true, refs: liveRefs.GetValueOrDefault(turn.Id)?.Keys.ToHashSet())
                            : keep ? [.. turn.Parts.Where(p => p.Kind != HistoryPartKind.Response), .. prior.Parts.Where(p => p.Kind == HistoryPartKind.Response)] : turn.Parts,
                    };
                    PruneRevisions(held[at]);
                }
                else if (fresh.All(t => t.Id != turn.Id)) { fresh.Add(turn); }
            }
            // Wire order repairs provisional/coalesced snapshots; clocks cannot.
            var ordered = page.Turns!.DistinctBy(t => t.Id).Select(t => held.Find(h => h.Id == t.Id)).OfType<HistoryTurn>().ToArray();
            var slots = held.Select((t, i) => (t, i)).Where(x => ordered.Any(t => t.Id == x.t.Id)).Select(x => x.i).ToArray();
            for (var i = 0; i < slots.Length; i++) { held[slots[i]] = ordered[i]; }
            added = fresh.Count;
            // Timestamps can tie or run backwards, so a new turn goes beside its page neighbour that is held, not by time.
            var order = page.Turns!.Select(t => t.Id).ToList();
            foreach (var turn in fresh)
            {
                var pos = order.IndexOf(turn.Id);
                var index = -1;
                for (var i = pos - 1; i >= 0 && index < 0; i--)
                {
                    var found = held.FindIndex(t => t.Id == order[i]);
                    if (found >= 0) { index = found + 1; }
                }
                for (var i = pos + 1; i < order.Count && index < 0; i++)
                {
                    index = held.FindIndex(t => t.Id == order[i]);
                }
                if (index < 0)
                {
                    // No turn of this page is held: by time, an older page above a tie and the newest page below it.
                    index = held.FindIndex(t => t.At == default || (atNewestEnd ? t.At > turn.At : t.At >= turn.At));
                    if (index < 0) { index = held.Count; }
                }
                held.Insert(index, turn);
            }
            if (atNewestEnd) { TrimOldest(); }
            else
            {
                var over = held.Count - HistoryLimits.Kept;
                if (over > 0)
                {
                    foreach (var turn in held.Skip(held.Count - over)) { live.Remove(turn.Id); identified.Remove(turn.Id); revisions.Remove(turn.Id); ForgetRefs(turn.Id); }
                    held.RemoveRange(held.Count - over, over);
                    NewestDropped = true;
                }
            }
        }
        return added;
    }

    HistoryTurn AdoptRefs(HistoryTurn prior, HistoryTurn page, HistoryTurn? requested)
    {
        if (!liveRefs.TryGetValue(prior.Id, out var refs)) { return prior; }
        var parts = prior.Parts.ToList();
        var slots = requested?.Parts.Where(p => p.Kind == HistoryPartKind.Response).ToArray() ?? [];
        bool Matches(HistoryPart p, HistoryPart q) => q.Kind == HistoryPartKind.Response && (p.Id == q.Id
            || p.Id.StartsWith($"{prior.Id}:live", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(q.Text)
            && p.Text?.Trim() == q.Text.Trim() && !prior.Parts.Any(r => r.Id == q.Id));
        Dictionary<string, int> Align(bool reverse)
        {
            var found = new Dictionary<string, int>(StringComparer.Ordinal);
            var previous = reverse ? page.Parts.Count : -1;
            foreach (var slot in reverse ? slots.Reverse() : slots)
            {
                var candidates = Enumerable.Range(0, page.Parts.Count).Where(i => (reverse ? i < previous : i > previous) && Matches(slot, page.Parts[i]));
                var at = (reverse ? candidates.Reverse() : candidates).FirstOrDefault(-1);
                if (at >= 0) { found[slot.Id] = at; previous = at; }
            }
            return found;
        }
        var first = Align(false);
        var last = Align(true);
        for (var n = 0; n < page.Parts.Count; n++)
        {
            var part = page.Parts[n];
            if (part.Kind != HistoryPartKind.Response) { continue; }
            var at = parts.FindIndex(p => p.Id == part.Id);
            // Equal words alone are not identity: both ordered alignments must agree.
            if (at < 0) { at = parts.FindIndex(p => first.GetValueOrDefault(p.Id, -1) == n && last.GetValueOrDefault(p.Id, -1) == n); }
            if (at < 0) { continue; }
            var oldId = parts[at].Id;
            if (oldId == part.Id)
            {
                // Promoted while the request ran: the page's time still marks it stored, so a truncated update cannot cut it.
                if (parts[at].At == default) { parts[at] = parts[at] with { At = part.At }; }
                continue;
            }
            parts[at] = parts[at] with { Id = part.Id, At = part.At };
            if (refs.Remove(oldId, out var reference)) { refs[part.Id] = reference; }
            if (live.TryGetValue(prior.Id, out var versions) && versions.Remove(oldId, out var version)) { versions[part.Id] = version; }
        }
        // A ref-only reply that grew during the request into words the page stores as several replies is those replies:
        // it keeps the first one's words, and its ref moves to the last, where the next ref's reply follows.
        for (var n = 0; n < page.Parts.Count; n++)
        {
            var part = page.Parts[n];
            var at = parts.FindIndex(p => p.Id == part.Id);
            if (at < 0 || string.IsNullOrEmpty(part.Text) || parts[at].Text == part.Text || !refs.TryGetValue(part.Id, out var reference)) { continue; }
            var text = part.Text;
            for (var k = n + 1; k < page.Parts.Count && page.Parts[k] is { Kind: HistoryPartKind.Response, Text: { Length: > 0 } next } fragment
                && parts.All(p => p.Id != fragment.Id) && parts[at].Text!.StartsWith(text + "\n\n", StringComparison.Ordinal); k++)
            {
                text += "\n\n" + next;
                if (text != parts[at].Text) { continue; }
                parts[at] = parts[at] with { Text = part.Text, Truncated = part.Truncated };
                refs.Remove(part.Id);
                refs[fragment.Id] = reference;
                break;
            }
        }
        return prior with { Parts = parts };
    }

    static IReadOnlyList<HistoryPart> MergeReplies(IReadOnlyList<HistoryPart> held, IReadOnlyList<HistoryPart> page, bool keepLive, HashSet<string>? keepItems = null, HashSet<string>? refs = null)
    {
        var parts = held.Where(p => p.Kind == HistoryPartKind.Response && !string.IsNullOrEmpty(p.Text)).ToList();
        var previous = -1;
        for (var n = 0; n < page.Count; n++)
        {
            var part = page[n];
            var at = parts.FindIndex(p => p.Id == part.Id);
            if (at >= 0)
            {
                if (!(keepItems?.Contains(part.Id) ?? keepLive)
                    || part.Text == parts[at].Text && !(part.Truncated == true && parts[at].Truncated != true)) { parts[at] = part; }
                previous = at;
                continue;
            }
            var next = page.Skip(n + 1).FirstOrDefault(p => parts.Any(h => h.Id == p.Id));
            var later = next is null ? parts.FindIndex(p => p.At == default && refs?.Contains(p.Id) == true) : parts.FindIndex(p => p.Id == next.Id);
            previous = previous >= 0 ? previous + 1 : later < 0 ? parts.Count : later;
            parts.Insert(previous, part);
        }
        // An id-less live part (#3649) has no id to be replaced by: it goes once a stored reply says the same words.
        parts.RemoveAll(p => p.Id.Contains(":live", StringComparison.Ordinal) && refs?.Contains(p.Id) != true
            && page.Any(q => q.Kind == HistoryPartKind.Response && q.Text?.Trim() == p.Text?.Trim()));
        var replies = parts.Where(p => p.Kind == HistoryPartKind.Response).TakeLast(HistoryLimits.TextsPerTurn).ToHashSet();
        return parts.Where(p => p.Kind != HistoryPartKind.Response || replies.Contains(p)).ToArray();
    }
}
