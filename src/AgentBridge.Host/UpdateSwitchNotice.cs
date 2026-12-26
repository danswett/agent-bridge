using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #8418 (part of #8397): when this machine's switch to a new release didn't take, the person's other
// devices hear it once, as a quiet machine notice (IManageNotices), not only on the machine's card.
// A switch is the app restarting into the release (Step "restarting": Update.exe started the old one
// again) or the release's host failing at start (Step "host-start", HostWatch: never retried, so said at
// once). The app retries a "restarting" failure itself (UpdateBackoff, 10 minutes doubling to an hour),
// so that one is held for RetryGrace and dropped if the release comes up meanwhile. What is held or
// said is in the profile (FileName), so the restarts an update causes neither lose nor repeat it:
// each release is said at most once on this machine. Downloads, checks, refusals and the host's own
// version-skew reading are not switches, and say nothing.
public sealed class UpdateSwitchNotice : IDisposable
{
    public static readonly TimeSpan RetryGrace = TimeSpan.FromMinutes(75);
    static readonly TimeSpan Stale = TimeSpan.FromDays(1);
    public const string FileName = "update-switch-notice.json";
    const int ReasonMax = 200;

    readonly string path;
    readonly IManageNotices notices;
    readonly string machineName;
    readonly Action<string> log;
    readonly TimeProvider time;
    readonly object gate = new();
    Journal journal = Empty;
    ITimer? timer;
    // False until the app's first report: a notice already due when this host starts waits for it (#8806).
    bool reconciled;

    // Pending: the notice held or due. Told: each release already said on this machine (newest last,
    // ToldMax of them), kept apart from Pending so a later release never makes it forget an earlier one.
    // HostStart: the release's own host failed, so the app running that release does not settle it.
    sealed record Pending(string Release, string Reason, DateTimeOffset Due, bool HostStart = false);
    sealed record Journal(Pending? Pending, string[] Told);
    static readonly Journal Empty = new(null, []);
    const int ToldMax = 50;

    public UpdateSwitchNotice(string folder, IManageNotices notices, string machineName, Action<string>? log = null, TimeProvider? time = null)
    {
        path = Path.Combine(folder, FileName);
        this.notices = notices;
        this.machineName = machineName;
        this.log = log ?? (_ => { });
        this.time = time ?? TimeProvider.System;
        try
        {
            var read = File.Exists(path) ? JsonSerializer.Deserialize<Journal>(File.ReadAllText(path)) : null;
            journal = read is null ? Empty : read with { Told = read.Told ?? [] };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            this.log($"update: the switch notice record could not be read ({e.GetType().Name}); starting afresh");
        }
        lock (gate) { Schedule(); }
    }

    public void Observe(UpdateState state)
    {
        lock (gate)
        {
            var first = !reconciled;
            reconciled = true;
            Reconcile(state);
            if (first) { Schedule(); }
        }
    }

    // Under gate.
    void Reconcile(UpdateState state)
    {
        if (journal.Pending is { } held && (state.Last?.Outcome == UpdateOutcome.Updated || !held.HostStart && Same(state.Current, held.Release)))
        {
            log($"update: {held.Release} came up; nothing to tell the other devices");
            Save(journal with { Pending = null });
            Schedule();
            return;
        }
        if (state.Last is not { Outcome: UpdateOutcome.Failed, Step: "restarting" or "host-start" } last) { return; }
        // The app sends its last result with every report: one from long ago (before this host
        // knew to say it) is old news.
        if (last.At < time.GetUtcNow() - Stale) { return; }
        // A release's host failing at start names it even when the app already runs it (#8806).
        var release = last.To is { Length: > 0 } to && (last.Step == "host-start" || !Same(to, state.Current)) ? to : state.Available ?? "a new release";
        if (journal.Told.Any(t => Same(t, release)) || journal.Pending is { } known && Same(known.Release, release)) { return; }
        var reason = last.Reason is { Length: > 0 } r ? r : "no reason given";
        if (reason.Length > ReasonMax) { reason = reason[..ReasonMax] + "…"; }
        var due = last.Step == "host-start" ? time.GetUtcNow() : last.At + RetryGrace;
        Save(journal with { Pending = new Pending(release, reason, due, last.Step == "host-start") });
        Schedule();
    }

    static bool Same(string? a, string? b) => a is not null && b is not null
        && string.Equals(UpdateVersions.Identity(a) ?? a, UpdateVersions.Identity(b) ?? b, StringComparison.OrdinalIgnoreCase);

    // Under gate.
    void Schedule()
    {
        timer?.Dispose();
        timer = null;
        if (journal.Pending is not { } held) { return; }
        if (held.Due < time.GetUtcNow() - Stale)
        {
            log($"update: the switch notice for {held.Release} is over a day old; dropped");
            Save(journal with { Pending = null });
            return;
        }
        var wait = held.Due - time.GetUtcNow();
        if (wait <= TimeSpan.Zero) { if (reconciled) { Send(); } return; }
        timer = time.CreateTimer(_ => { lock (gate) { if (journal.Pending is { } p && p.Due <= time.GetUtcNow()) { Send(); } } },
            null, wait, Timeout.InfiniteTimeSpan);
    }

    // Under gate. Recorded as told, on disk, before it is sent: a crash between says it never rather
    // than twice, and one that can't be recorded isn't sent (held in memory only, so the next start,
    // reading the app's report again, tries again).
    void Send()
    {
        var before = journal;
        var held = before.Pending!;
        if (!Save(new Journal(null, [.. before.Told.Append(held.Release).TakeLast(ToldMax)])))
        {
            journal = before;
            log($"update: the other devices were not told the switch to {held.Release} didn't take: it could not be recorded as told");
            return;
        }
        log($"update: telling the other devices the switch to {held.Release} didn't take");
        var body = $"{machineName} could not switch to {held.Release}. The update failed: {Sentence(held.Reason)}";
        _ = notices.Notify("", machineName, body).ContinueWith(t => log($"update: the switch notice was not sent ({t.Exception!.InnerException?.GetType().Name})"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    static string Sentence(string s) => ".!?…".Contains(s[^1]) ? s : s + ".";

    // Memory follows every change; whether it reached the disk is returned, and only sending depends on it.
    bool Save(Journal next)
    {
        journal = next;
        try
        {
            if (next is { Pending: null, Told: [] }) { File.Delete(path); }
            else { DurableText.Replace(path + ".tmp", path, JsonSerializer.Serialize(next)); }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"update: the switch notice record could not be saved ({e.GetType().Name})");
            return false;
        }
    }

    public void Dispose()
    {
        lock (gate) { timer?.Dispose(); timer = null; }
    }
}
