namespace AgentBridge.Inbox.Keeper;

// A keeper's wedge report (inbox-contract §6). ACP takes one prompt per turn, so a turn that never ends (an agent looping on compaction, a
// response lost) holds every later prompt, and the session's mail only ever reads "queued" while the keeper and runtime look alive. The keeper
// says so in its host's log: once a turn with prompts held behind it has run After, then again each time its age doubles. It reports, never
// recovers: cancelling a turn could end long work a person wants, so ending or restarting the session stays a person's (or a lead's) call.
public static class KeeperWatch
{
    public const string Code = "[keeper-turn-long]", OldCode = "[keeper-mail-old]";
    public static readonly TimeSpan After = TimeSpan.FromMinutes(30), Every = TimeSpan.FromMinutes(1);

    // The line to log now, or null. reported is this watch's memory: the turn last reported and the age it was last reported at. oldest (#8600)
    // is the oldest op waiting behind the turn and when it was admitted, when the keeper knows it.
    public static string? Check((string Turn, DateTimeOffset Since, int Held)? running, DateTimeOffset now, TimeSpan after, ref (string? Turn, TimeSpan Age) reported,
        (Guid Op, DateTimeOffset Since)? oldest = null)
    {
        if (running is not { Held: > 0 } r) { return null; }
        var age = now - r.Since;
        var due = reported.Turn == r.Turn ? reported.Age * 2 : after;
        if (age < due) { return null; }
        reported = (r.Turn, age);
        var first = oldest is { } o ? $" the oldest, op {o.Op:D}, has waited {(int)(now - o.Since).TotalMinutes} min;" : "";
        return $"{Code} turn {r.Turn} has run {(int)age.TotalMinutes} min with {r.Held} prompt(s) held behind it;{first} they are delivered only once the agent "
            + "ends that turn (ACP takes one prompt per turn). End or restart the session if it is stuck.";
    }

    // #8600 (Eng R7b): the line to log when the oldest queued op has waited after, once per op, whether or not a turn is running. warned is the
    // ops warned of, kept in order: an op can stop being the oldest and become it again (unsupported, then retried; Q17 on #8657), so the last
    // alone is not enough. The watch sees only the oldest, never when an op leaves the backlog, so the memory is bounded instead: past
    // Remembered, the earliest warned is forgotten. Report-only, like Check.
    public const int Remembered = 256;

    public static string? CheckOldest((Guid Op, DateTimeOffset Since)? oldest, DateTimeOffset now, TimeSpan after, List<Guid> warned)
    {
        if (oldest is not { } o || now - o.Since < after || warned.Contains(o.Op)) { return null; }
        warned.Add(o.Op);
        if (warned.Count > Remembered) { warned.RemoveAt(0); }
        return $"{OldCode} op {o.Op:D} has been queued {(int)(now - o.Since).TotalMinutes} min without delivery. End or restart the session if it is stuck.";
    }

    public static async Task RunAsync(Func<(string Turn, DateTimeOffset Since, int Held)?> running, Func<DateTimeOffset> clock, Action<string> log,
        TimeSpan every, TimeSpan after, CancellationToken ct, Func<(Guid Op, DateTimeOffset Since)?>? oldest = null)
    {
        (string? Turn, TimeSpan Age) reported = (null, TimeSpan.Zero);
        var warned = new List<Guid>();
        try
        {
            while (true)
            {
                await Task.Delay(every, ct);
                var (r, first, now) = (running(), oldest?.Invoke(), clock());
                if (Check(r, now, after, ref reported, r is { Held: > 0 } ? first : null) is { } line) { log(line); }
                if (CheckOldest(first, now, after, warned) is { } old) { log(old); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
