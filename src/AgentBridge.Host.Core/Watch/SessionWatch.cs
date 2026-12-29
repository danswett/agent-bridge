using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Watch;

// Host is R5 (#6579): about the machine, not a session, so it has no session, no owner and host-built Text.
public enum WatchRule { Prompt, Idle, Missing, Finished, Host }

// One notice for the person (always) and for Owner (the agent that launched the session), when the host has an owner record.
// Final is the one last "still stuck, no further reminders" notice after the episode cap.
public sealed record WatchNotice(WatchRule Rule, string Session, string? Owner, TimeSpan InState, bool Final)
{
    public string? Question { get; init; }
    public DateTimeOffset Since { get; init; }
    public string? Text { get; init; }
    // Host (R5) only: which host condition the notice is about, so a queued one is dropped once that condition has cleared.
    public string? Condition { get; init; }
}

public sealed record WatchSettings
{
    public bool Enabled { get; init; } = true;
    public IReadOnlySet<WatchRule> Rules { get; init; } = new HashSet<WatchRule>(Enum.GetValues<WatchRule>());
    public TimeSpan PromptAfter { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan IdleAfter { get; init; } = TimeSpan.FromMinutes(20);
    // R4: a delivered session idle this long is OFFERED for ending (the host ends nothing).
    public TimeSpan FinishedAfter { get; init; } = TimeSpan.FromMinutes(30);
    // R3: a missing session is forgotten this long after it was first noticed missing.
    public TimeSpan MissingForget { get; init; } = TimeSpan.FromHours(24);
    // The same episode is not noticed again within this long (#4262: 30 minutes).
    public TimeSpan Repeat { get; init; } = TimeSpan.FromMinutes(30);
    // At most this many notices for one episode, then one final notice, then silence until the state changes.
    public int MaxPerEpisode { get; init; } = 3;
}

// The pure decision for R1 (at a prompt), R2 (idle with work that never delivered), R3 (an owned session that vanished) and R4 (delivered,
// then idle: an offer) in docs/design/session-watch.md. It reads sessions and says what to notice; it never sends, answers, types or ends
// anything. ownerOf is the host's durable owner record (S1b); null means no owner, so the person only. ended says whether a session's
// end is explained (a stop or `fleet end` on record, or a clean exit); with no end source (null) R3 stays off. launched says whether an agent
// launched the session (the always-on launch owner log); it keeps fleet sessions out of R4 even when the owner rules are off (#10326).
public sealed class SessionWatch(WatchSettings settings, Func<string, string?> ownerOf, Func<string, bool>? ended = null,
    Func<string, bool>? launched = null)
{
    // Pending: a new idle episode first seen with the previous answer; unlike Unknown (a restart), a later answer resolves it.
    enum Delivery { Unknown, No, Yes, Pending }

    sealed record Tracked(bool DelegateWait, Delivery Delivery, DateTimeOffset IdleSince, string MainResponse, bool MainRunning);
    readonly Dictionary<string, Tracked> seen = [];
    readonly Dictionary<(WatchRule, string), (DateTimeOffset Since, DateTimeOffset Last, int Count)> ledger = [];
    readonly HashSet<string> owned = [];
    readonly Dictionary<string, DateTimeOffset> missingSince = [];

    // held: discovery is held, so absence decides nothing and nothing is judged or forgotten this pass.
    public IReadOnlyList<WatchNotice> Evaluate(IReadOnlyList<Session> sessions, DateTimeOffset now, bool held = false)
    {
        if (held) return [];
        if (!settings.Enabled) { foreach (var s in sessions) Track(s); Forget(sessions); return []; }
        var notices = new List<WatchNotice>();
        var live = new HashSet<(WatchRule, string)>();
        foreach (var s in sessions)
        {
            var delivery = Track(s);
            var inState = now - s.StatusSince;
            var owner = ownerOf(s.Id);
            missingSince.Remove(s.Id);
            if (owner is null) owned.Remove(s.Id);
            else if (ended is not null) owned.Add(s.Id);
            WatchRule? rule = s.Status switch
            {
                SessionStatus.Waiting when inState >= settings.PromptAfter => WatchRule.Prompt,
                SessionStatus.Idle when owner is not null && delivery == Delivery.No && inState >= settings.IdleAfter => WatchRule.Idle,
                // Person sessions only: a fleet session idle between tasks is not finished, owner rules on or off (#10326).
                SessionStatus.Idle when owner is null && launched?.Invoke(s.Id) != true && delivery == Delivery.Yes && inState >= settings.FinishedAfter => WatchRule.Finished,
                _ => null,
            };
            if (rule is not { } r || !settings.Rules.Contains(r)) continue;
            var key = (r, s.Id);
            live.Add(key);
            if (Due(key, s.StatusSince, now, out var final)) notices.Add(new WatchNotice(r, s.Id, owner, inState, final) { Question = s.Question?.Id, Since = s.StatusSince });
        }
        var ids = sessions.Select(s => s.Id).ToHashSet();
        if (settings.Rules.Contains(WatchRule.Missing) && ended is not null)
        {
            foreach (var id in owned.Where(id => !ids.Contains(id)).ToList())
            {
                var owner = ownerOf(id);
                if (owner is null || ended(id)) { owned.Remove(id); missingSince.Remove(id); continue; }
                if (!missingSince.TryGetValue(id, out var since)) missingSince[id] = since = now;
                if (now - since > settings.MissingForget) { owned.Remove(id); missingSince.Remove(id); continue; }
                var key = (WatchRule.Missing, id);
                live.Add(key);
                if (Due(key, since, now, out var final)) notices.Add(new WatchNotice(WatchRule.Missing, id, owner, now - since, final));
            }
        }
        // A session that left the state, or went away, starts a fresh episode next time.
        foreach (var k in ledger.Keys.Where(k => !live.Contains(k)).ToList()) ledger.Remove(k);
        Forget(sessions);
        return notices;
    }

    // What a session that is gone leaves behind in the delivery tracker is dropped with it.
    void Forget(IReadOnlyList<Session> sessions)
    {
        var ids = sessions.Select(s => s.Id).ToHashSet();
        foreach (var id in seen.Keys.Where(id => !ids.Contains(id)).ToList()) seen.Remove(id);
    }

    // One notice per episode (the same state since the same moment), then every Repeat, MaxPerEpisode in all, then one final one, then silence.
    bool Due((WatchRule, string) key, DateTimeOffset since, DateTimeOffset now, out bool final)
    {
        final = false;
        var cap = Math.Max(1, settings.MaxPerEpisode);
        if (ledger.TryGetValue(key, out var was) && was.Since == since)
        {
            if (was.Count > cap || now - was.Last < settings.Repeat) return false;
            final = was.Count == cap;
            ledger[key] = (was.Since, now, was.Count + 1);
            return true;
        }
        ledger[key] = (since, now, 1);
        return true;
    }

    // Keep the main-turn baseline across delegate waits, as PushNotifier does. Delivery belongs
    // to one idle episode: a turn entirely between samples must not inherit the previous answer.
    Delivery Track(Session s)
    {
        var response = NotificationClasses.MainResponse(s) ?? "";
        var known = seen.TryGetValue(s.Id, out var was);
        was ??= new(false, s.Status == SessionStatus.Idle ? Delivery.Unknown : Delivery.No, s.StatusSince, response, false);
        var changed = known && response != was.MainResponse;
        var turnRan = known && (was.MainRunning || was.DelegateWait && changed);
        var delivery = was.Delivery;
        var failed = s.Attention is { Kind: AttentionKind.Error or AttentionKind.SignInNeeded };
        if (s.Status == SessionStatus.Working || failed)
            delivery = Delivery.No;
        else if (s.Status == SessionStatus.Idle && turnRan)
            delivery = string.IsNullOrWhiteSpace(response) ? Delivery.No : Delivery.Yes;
        else if (s.Status == SessionStatus.Idle && known && s.StatusSince != was.IdleSince)
            delivery = changed && !string.IsNullOrWhiteSpace(response) ? Delivery.Yes : Delivery.Pending;
        else if (s.Status == SessionStatus.Idle && was.Delivery == Delivery.Pending && changed && !string.IsNullOrWhiteSpace(response))
            delivery = Delivery.Yes;
        var mainVisible = s.WaitingOn is null;
        seen[s.Id] = new(s.Status == SessionStatus.Waiting && !mainVisible, delivery,
            s.Status == SessionStatus.Idle ? s.StatusSince : was.IdleSince,
            mainVisible || !known || failed ? response : was.MainResponse,
            !failed && (mainVisible ? s.Status is SessionStatus.Working or SessionStatus.Waiting : was.MainRunning));
        return delivery;
    }
}
