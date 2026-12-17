using AgentBridge.Inbox.Host;

namespace AgentBridge.Inbox.Update;

public enum UpdatePhase { Quiescing, Stopped, Starting, Closed }

// §7.2: the bounded update-generation record, committed before the host quiesces and closed on its authenticated Running handback.
public sealed record UpdateGeneration(string Account, string DeviceId, long Generation, DateTimeOffset Start, DateTimeOffset Deadline, UpdatePhase Phase);

// Where the record is kept: one current record, replaced only by compare-and-set against the one read. Durable storage in the account
// store's control budget is a later cut; this one is fake-qualified only.
public interface IUpdateGenerations
{
    UpdateGeneration? Current { get; }
    bool Commit(UpdateGeneration? expected, UpdateGeneration next);
}

public enum Availability { Unknown, Updating, Overdue, Refused }
public sealed record AvailabilityAnswer(Availability State, string? Pending = null, TimeSpan? RetryAfter = null, long? Generation = null, string? Refused = null);

// f-u1 (§7.2, the e-s/f-u Stopped status): the host's side of the update-generation record and the update-independent supervisor's
// QueryAvailability answer while the host is stopped. INERT: nothing constructs it yet; the supervisor process, its transport ownership
// and durable storage are later f-u cuts, and senders consulting it are e-s. Narrowest readings, open:
// - the caller is authenticated by the existing transport: account and target device are what it proved, never what a body claims;
// - only an open (not closed) generation for this account and exact device, started and not before its start, answers updating, with
//   retryAfter to its deadline; past the deadline it answers overdue afresh each time; anything else is unknown, never fabricated updating;
// - the kill switch refuses before anything else; the answer never takes message or launch custody;
// - one generation at a time: Begin refuses while one is open, so a host that crashed mid-update closes it at its next Running handback.
public sealed class UpdateAvailability(IUpdateGenerations generations, string account, string deviceId, Func<DateTimeOffset> clock, Func<bool> killed)
{
    public const string Updating = InboxHost.Updating, Overdue = InboxHost.Overdue, KillSwitch = "kill-switch";

    // Host: before quiescing. Null when a generation is still open or another writer won.
    public UpdateGeneration? Begin(TimeSpan window)
    {
        if (window <= TimeSpan.Zero) { throw new ArgumentOutOfRangeException(nameof(window)); }
        var current = generations.Current;
        if (current is { } open && Open(open)) { return null; }
        var now = clock();
        var next = new UpdateGeneration(account, deviceId, (current?.Generation ?? 0) + 1, now, now + window, UpdatePhase.Quiescing);
        return generations.Commit(current, next) ? next : null;
    }

    // Host: moves its generation forward only (Quiescing, Stopped, Starting, Closed); a stale generation or a backward move changes nothing.
    public bool Advance(long generation, UpdatePhase phase)
    {
        var current = generations.Current;
        return Enum.IsDefined(phase) && current is { } g && Mine(g) && Open(g) && g.Generation == generation && phase > g.Phase
            && generations.Commit(g, g with { Phase = phase });
    }

    // Host at its authenticated Running handback: closes whatever generation is open, including one left by a crash mid-update.
    public bool Close() => generations.Current is { } g && Mine(g) && Open(g) && generations.Commit(g, g with { Phase = UpdatePhase.Closed });

    // Only this host's own record is moved, and only an open one: a closed generation never reopens.
    bool Mine(UpdateGeneration g) => g.Account == account && g.DeviceId == deviceId;
    static bool Open(UpdateGeneration g) => g.Phase is UpdatePhase.Quiescing or UpdatePhase.Stopped or UpdatePhase.Starting;

    // Supervisor while the host is stopped: the answer for an authenticated caller of this account asking about this exact device.
    public AvailabilityAnswer Query(string callerAccount, string targetDevice)
    {
        if (killed()) { return new(Availability.Refused, Refused: KillSwitch); }
        var now = clock();
        if (callerAccount != account || targetDevice != deviceId
            || generations.Current is not { } g || !Mine(g) || !Open(g) || now < g.Start)
        { return new(Availability.Unknown); }
        return now < g.Deadline ? new(Availability.Updating, Updating, g.Deadline - now, g.Generation) : new(Availability.Overdue, Overdue, null, g.Generation);
    }
}
