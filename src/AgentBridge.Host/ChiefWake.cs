namespace AgentBridge.Host;

// S59 (owner, Jan 1, 2027 15:05 PT): the Chief has no timer of its own (a loop in its session dies when the host resumes it, and a
// scheduled task has no credential to send with), so the host wakes it. Every agents.chiefWake minutes, counted from host start, the
// session in the Chief seat here gets one short host mail (sender agent-bridge-host), queued like any other, so a running turn is never
// interrupted. The seat is read at each wake, so a handoff or a resume is followed; nobody seated, or a holder not live here, gets nothing.
// At most one wake waits per holder: while the last is still queued, none is added. Memory only: a restart may add one more.
internal sealed class ChiefWake(TimeProvider time, Action<string>? log = null)
{
    public const int MinMinutes = 5, MaxMinutes = 120;
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    // agents.chiefWake, read at each tick; 0 is off.
    public Func<int>? Minutes { get; set; }
    // The live, seated Chief session here, or null.
    public Func<string?>? Holder { get; set; }
    // Host mail (to, request, text); true once it is taken.
    public Func<string, Guid, string, Task<bool>>? Send { get; set; }
    // Whether that request to that session is still waiting to be read.
    public Func<string, Guid, bool>? Pending { get; set; }
    DateTimeOffset last = time.GetUtcNow();
    (string To, Guid Request)? sent;

    public async Task<bool> TickAsync()
    {
        var now = time.GetUtcNow();
        var minutes = Minutes?.Invoke() ?? 0;
        // Off, the interval restarts when it is turned on.
        if (minutes <= 0) { last = now; return false; }
        if (now - last < TimeSpan.FromMinutes(minutes)) { return false; }
        last = now;
        if (Send is not { } send || Holder?.Invoke() is not { } to) { return false; }
        if (sent is { } prior && string.Equals(prior.To, to, StringComparison.OrdinalIgnoreCase) && Pending?.Invoke(prior.To, prior.Request) != false) { return false; }
        var request = Guid.NewGuid();
        if (!await send(to, request, Text(now, minutes)).ConfigureAwait(false)) { return false; }
        sent = (to, request);
        log?.Invoke($"chief wake -> {to[..Math.Min(8, to.Length)]}");
        return true;
    }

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
