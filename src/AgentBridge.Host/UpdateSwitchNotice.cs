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
    Record? record;
    ITimer? timer;

    sealed record Record(string Release, string Reason, DateTimeOffset Due, bool Sent);

    public UpdateSwitchNotice(string folder, IManageNotices notices, string machineName, Action<string>? log = null, TimeProvider? time = null)
    {
        path = Path.Combine(folder, FileName);
        this.notices = notices;
        this.machineName = machineName;
        this.log = log ?? (_ => { });
        this.time = time ?? TimeProvider.System;
        try { record = File.Exists(path) ? JsonSerializer.Deserialize<Record>(File.ReadAllText(path)) : null; }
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
            if (record is { Sent: false } held && (state.Last?.Outcome == UpdateOutcome.Updated || Same(state.Current, held.Release)))
            {
                log($"update: {held.Release} came up; nothing to tell the other devices");
                Save(null);
                return;
            }
            if (state.Last is not { Outcome: UpdateOutcome.Failed, Step: "restarting" or "host-start" } last) { return; }
            // The app sends its last result with every report: one from long ago (before this host
            // knew to say it) is old news.
            if (last.At < time.GetUtcNow() - Stale) { return; }
            var release = last.To is { Length: > 0 } to && !Same(to, state.Current) ? to : state.Available ?? "a new release";
            if (record is { } known && Same(known.Release, release)) { return; }
            var reason = last.Reason is { Length: > 0 } r ? r : "no reason given";
            if (reason.Length > ReasonMax) { reason = reason[..ReasonMax] + "…"; }
            var due = last.Step == "host-start" ? time.GetUtcNow() : last.At + RetryGrace;
            Save(new Record(release, reason, due, false));
            Schedule();
        }
    }

    static bool Same(string? a, string? b) => a is not null && b is not null
        && string.Equals(UpdateVersions.Identity(a) ?? a, UpdateVersions.Identity(b) ?? b, StringComparison.OrdinalIgnoreCase);

    // Under gate.
    void Schedule()
    {
        timer?.Dispose();
        timer = null;
        if (record is not { Sent: false } held) { return; }
        var wait = held.Due - time.GetUtcNow();
        if (wait <= TimeSpan.Zero) { Send(); return; }
        timer = time.CreateTimer(_ => { lock (gate) { if (record is { Sent: false } r && r.Due <= time.GetUtcNow()) { Send(); } } },
            null, wait, Timeout.InfiniteTimeSpan);
    }

    // Under gate. Recorded as said before it is sent: a crash between says it never rather than twice.
    void Send()
    {
        var held = record!;
        Save(held with { Sent = true });
        log($"update: telling the other devices the switch to {held.Release} didn't take");
        var body = $"{machineName} could not switch to {held.Release}. The update failed: {Sentence(held.Reason)}";
        _ = notices.Notify("", machineName, body).ContinueWith(t => log($"update: the switch notice was not sent ({t.Exception!.InnerException?.GetType().Name})"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    static string Sentence(string s) => ".!?…".Contains(s[^1]) ? s : s + ".";

    void Save(Record? next)
    {
        record = next;
        try
        {
            if (next is null) { File.Delete(path); }
            else { DurableText.Replace(path + ".tmp", path, JsonSerializer.Serialize(next)); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"update: the switch notice record could not be saved ({e.GetType().Name})");
        }
    }

    public void Dispose()
    {
        lock (gate) { timer?.Dispose(); timer = null; }
    }
}
