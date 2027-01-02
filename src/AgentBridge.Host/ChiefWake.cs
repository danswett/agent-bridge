using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;

namespace AgentBridge.Host;

// S59 (owner, Jan 1, 2027 15:05 PT): the Chief has no timer of its own (a loop in its session dies when the host resumes it, and a
// scheduled task has no credential to send with), so the host wakes it. Every agents.chiefWake minutes, counted from host start, the
// session in the Chief seat here gets one short host mail (sender agent-bridge-host), queued like any other mail: it waits for a running
// turn, and may be steered into a long one as other queued mail is. The seat is read at each wake, so a handoff or a resume is followed;
// nobody seated, or a holder not live here, gets nothing. While a session's last wake is unread, none is added, but a wake left unread
// more than one interval holds nothing back, so a stuck receipt costs at most one wake. Memory only: a restart may add one more.
internal sealed class ChiefWake(TimeProvider time, Action<string>? log = null)
{
    public const int MinMinutes = 5, MaxMinutes = 120;
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    // agents.chiefWake, read at each tick; 0 is off.
    public Func<int>? Minutes { get; set; }
    // A bad agents.chiefWake, said once: it turns only the wake off.
    public Func<string?>? Problem { get; set; }
    // The live, seated Chief session here, or null.
    public Func<string?>? Holder { get; set; }
    // Host mail (to, request, text); true once it is taken.
    public Func<string, Guid, string, Task<bool>>? Send { get; set; }
    // Whether that request to that session is still waiting to be read; null when that cannot be told (then it is not).
    public Func<string, Guid, bool?>? Pending { get; set; }
    DateTimeOffset last = time.GetUtcNow();
    readonly Dictionary<string, (Guid Request, DateTimeOffset At)> sent = new(StringComparer.OrdinalIgnoreCase);
    string? problemSaid;
    bool unknownSaid;

    public async Task<bool> TickAsync()
    {
        var now = time.GetUtcNow();
        var problem = Problem?.Invoke();
        if (problem is not null && problem != problemSaid) { log?.Invoke($"chief wake: {problem}"); }
        problemSaid = problem;
        var minutes = Minutes?.Invoke() ?? 0;
        // Off, the interval restarts when it is turned on.
        if (minutes <= 0) { last = now; return false; }
        var interval = TimeSpan.FromMinutes(minutes);
        if (now - last < interval) { return false; }
        last = now;
        // Older than one interval (at the minute's check): never held back by again.
        lock (sent) { foreach (var old in sent.Where(s => now - s.Value.At >= interval + Every).Select(s => s.Key).ToList()) { sent.Remove(old); } }
        if (Send is not { } send || Holder?.Invoke() is not { } to) { return false; }
        if (Outstanding(to) is { } prior && Unread(to, prior)) { return false; }
        var request = Guid.NewGuid();
        if (!await send(to, request, Text(now, minutes)).ConfigureAwait(false)) { return false; }
        lock (sent) { sent[to] = (request, now); }
        log?.Invoke($"chief wake -> {to[..Math.Min(8, to.Length)]}");
        return true;
    }

    // The last wake sent to that session and not yet let go, if any.
    internal Guid? Outstanding(string session) { lock (sent) { return sent.TryGetValue(session, out var s) ? s.Request : null; } }

    bool Unread(string to, Guid request)
    {
        bool? pending;
        try { pending = Pending?.Invoke(to, request); }
        catch (Exception e) when (e is not OutOfMemoryException) { pending = null; }
        if (pending is null && !unknownSaid) { unknownSaid = true; log?.Invoke("chief wake: whether the last wake was read cannot be told; waking anyway"); }
        return pending == true;
    }

    // The host mail's own state: in the inbox, unread while queued or admitted and not yet final (a settled steer is final, and read or
    // not, holds nothing back); in the lane, while pending or queued. Null when the inbox cannot be read.
    internal static bool? HostMailPending(bool owned, Func<Receipt?>? inbox, Func<DeliveryOfferStatus?> lane)
    {
        if (!owned) { return lane()?.State is DeliveryOfferState.Pending or DeliveryOfferState.Queued; }
        if (inbox is null) { return null; }
        return inbox() is { IsTerminal: false, State: ReceiptState.Queued or ReceiptState.ProviderAdmitted };
    }
    // #10771: every wake still queued in a session's inbox, whatever the seat or this class's coalescing memory did since (and across a
    // restart): host mail (sender agent-bridge-host) whose words are a wake's. Read by the stuck-turn cancel, which never counts them.
    internal const string Sender = "agent-bridge-host";
    internal static int WakesHeld(InboxStore store, string session) =>
        store.Waiting(session).Count(w => w.Verb == Verb.Append && Behind(w.Reason) && store.Load(w.Op) is { Origin: { Kind: OriginKind.Agent, Session: Sender } } e
            && e.Fields.ContentType == "text/plain" && Encoding.UTF8.GetString(e.Fields.Payload.Span) is var text
            && text.StartsWith("WAKE ", StringComparison.Ordinal) && text.Contains(" PT (host chiefWake every ", StringComparison.Ordinal));
    // As KeeperDrain.Backlog counts a turn's held mail: one held for good or unsupported is not behind it, so it is not excluded either.
    static bool Behind(string? why) => why is null || !why.StartsWith(AgentBridge.Inbox.Host.InboxHost.Held, StringComparison.Ordinal) && !why.StartsWith("unsupported:", StringComparison.Ordinal);

    internal static string Text(DateTimeOffset now, int minutes) =>
        $"WAKE {Pacific(now):HH\\:mm} PT (host chiefWake every {minutes} min): check releases, open PRs, reviewers, host health; update the owner.";

    static DateTimeOffset Pacific(DateTimeOffset now)
    {
        foreach (var id in new[] { "America/Los_Angeles", "Pacific Standard Time" })
        {
            try { return TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(id)); }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return now.ToOffset(TimeSpan.FromHours(-8));
    }

    // The seat's holder when it names chiefRole and live says its seated incarnation still holds it here; an unreadable seat is nobody.
    internal static string? Seated(string folder, string? chiefRole, Func<string, int, DateTimeOffset, bool> live)
    {
        try
        {
            return chiefRole is { Length: > 0 } && ChiefSeat.Read(folder) is ({ } seat, true) && seat.Role == chiefRole
                && live(seat.Session, seat.Pid, seat.Started) ? seat.Session : null;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return null; }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Every, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { await TickAsync().ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException) { log?.Invoke($"chief wake failed: {e.GetType().Name}"); }
            }
        }
        catch (OperationCanceledException) { }
    }
}
