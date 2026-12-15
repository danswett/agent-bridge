using System.Diagnostics;
using System.Reflection;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Diagnostics;

// An exception as the journal may keep it: its type and the frames it passed through, each as
// declaring type and method name, taken from the runtime's metadata. Never its message, its
// ToString, its stack trace text, its data or its inner exceptions: those carry whatever the
// failing code was holding (a prompt, a path, an account, a token). Frames are read without file
// information, so no source path or line is ever looked up. Names come only from the journal's
// closed sets (JournalIdentifiers), by the type and method themselves: anything else is
// <unrecognized> or <external>, never its own name.
public static class ExceptionShape
{
    static ExceptionShape() => TrustProduct();

    // This assembly and the hook contract it reads: the product code whose frames the host's
    // journal names. Public for a process reading the host's records (the Windows app), which
    // lists the same names by the same assemblies; the host's own executable is in neither.
    public static void TrustProduct()
    {
        JournalIdentifiers.Trust(typeof(ExceptionShape).Assembly);
        JournalIdentifiers.Trust(typeof(AgentBridge.Hooks.SpoolContract).Assembly);
    }

    public static JournalException Project(Exception e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var type = JournalIdentifiers.TypeName(e.GetType()) ?? JournalContract.Unrecognized;
        var frames = new List<JournalFrame>();
        foreach (var frame in new StackTrace(e, fNeedFileInfo: false).GetFrames())
        {
            var kept = JournalIdentifiers.FrameOf(frame.GetMethod()) ?? new JournalFrame(JournalContract.External, JournalContract.External);
            if (kept.Type == JournalContract.External && frames.Count > 0 && frames[^1].Type == JournalContract.External) { continue; }
            frames.Add(kept);
            // One past the bound, so the journal marks the frames truncated.
            if (frames.Count > JournalContract.MaxFrames) { break; }
        }
        return new JournalException(type, frames);
    }
}

// UpdateStep's code: the step of the app's update flow (AutoUpdater). Numbers are kept as they are once shipped.
public enum UpdateStepCode { Check = 1, Download = 2, Install = 3, HostRestart = 4 }

// A delivery record's code is lane * 100 + reason (#737 S3). Numbers are kept as they are once shipped.
public enum DeliveryLaneCode { Typed = 1, Mailbox = 2, Doorbell = 3 }

public enum DeliveryReasonCode
{
    None = 0,
    Unconfirmed = 1,
    JournalUnavailable = 2,
    Ttl = 3,
    Superseded = 4,
    TargetEnded = 5,
    Revoked = 6,
    PayloadUnavailable = 7,
    InvalidBody = 8,
    NoDispatcher = 9,
    AuthorityChanged = 10,
    LaneStopped = 11,
    InvalidDurableBinding = 12,
    QueueUnavailable = 13,
    PriorityRefused = 14,
    TooLargeToVerify = 15,
    Purged = 16,
    AccountChanged = 17,
    StaleRetry = 18,
    LaneClear = 19,
    NotTyped = 20,
    LowDisk = 21,
    StoreFull = 22,
    MailboxUnavailable = 23,
    Other = 99,
}

// Records for the journal's producers, from typed values only.
public static class JournalEvents
{
    public static JournalEntry Failure(JournalKind kind, Exception e, JournalOutcome outcome = JournalOutcome.Failed, string? version = null) =>
        JournalContract.Draft(kind, outcome, version: version, exception: ExceptionShape.Project(e));

    // An unhandled exception, or an unhandled throw of something that is not an Exception.
    public static JournalEntry Crash(object? thrown, string? version) =>
        thrown is Exception e
            ? Failure(JournalKind.UnhandledException, e, version: version)
            : JournalContract.Draft(JournalKind.UnhandledException, JournalOutcome.Failed, version: version,
                exception: new JournalException(JournalContract.Unrecognized, []));

    // The relay connection (#737 S2): an outcome, a close code and a duration, never the relay's
    // address, a token or an exception's message.
    public static JournalEntry RelayConnected(TimeSpan connectTook, string? version = null) =>
        JournalContract.Draft(JournalKind.RelayConnected, JournalOutcome.Ok, version: version, durationMs: Millis(connectTook));

    // A refusal by the relay is its close code alone. Any other failure is its type and frames
    // (ExceptionShape.Project), or only Cancelled when the attempt was cancelled.
    public static JournalEntry RelayConnectFailed(Exception e, int? refusedCode, TimeSpan took, string? version = null)
    {
        ArgumentNullException.ThrowIfNull(e);
        var duration = Millis(took);
        if (refusedCode is not null) { return JournalContract.Draft(JournalKind.RelayConnectFailed, JournalOutcome.Refused, refusedCode, version, duration); }
        if (e is OperationCanceledException) { return JournalContract.Draft(JournalKind.RelayConnectFailed, JournalOutcome.Cancelled, version: version, durationMs: duration); }
        return JournalContract.Draft(JournalKind.RelayConnectFailed, JournalOutcome.Failed, version: version, durationMs: duration, exception: ExceptionShape.Project(e));
    }

    // An established connection ending: a normal close is Ok, a close code the relay chose
    // (4000s) Refused, and anything else (none, or the transport's) Unavailable.
    public static JournalEntry RelayClosed(int? closeCode, TimeSpan connectedFor, string? version = null) =>
        JournalContract.Draft(JournalKind.RelayClosed,
            closeCode switch { 1000 => JournalOutcome.Ok, >= 4000 and <= 4999 => JournalOutcome.Refused, _ => JournalOutcome.Unavailable },
            closeCode, version, Millis(connectedFor));

    static long Millis(TimeSpan t) => (long)t.TotalMilliseconds;

    // The host is serving. Only the release, never a machine name or path.
    public static JournalEntry HostStarted(string? version) =>
        JournalContract.Draft(JournalKind.HostStarted, JournalOutcome.Ok, version: version);

    // The serve loop ended: normally (no failure), by a cancellation nobody caught, or by an
    // exception, kept as its type and frames only.
    public static JournalEntry HostStopped(Exception? failure, string? version) =>
        failure is null
            ? JournalContract.Draft(JournalKind.HostStopped, JournalOutcome.Ok, version: version)
            : Failure(JournalKind.HostStopped, failure, failure is OperationCanceledException ? JournalOutcome.Cancelled : JournalOutcome.Failed, version);

    // A finished launch or resume (#737 S4): its outcome, and as the code the agent's place in
    // the launcher list (1 is the first), none when the request named no known agent. Never the
    // workspace, prompt, arguments or the outcome's free-text reason.
    public static JournalEntry LaunchRequested(LaunchOutcome outcome, int? agentIndex)
    {
        return JournalContract.Draft(JournalKind.LaunchRequested, outcome switch
        {
            LaunchOutcome.Started => JournalOutcome.Ok,
            LaunchOutcome.Unconfirmed => JournalOutcome.TimedOut,
            LaunchOutcome.Busy => JournalOutcome.Unavailable,
            LaunchOutcome.Refused => JournalOutcome.Refused,
            _ => JournalOutcome.Failed,
        }, agentIndex);
    }

    // An update step (#737 S5): which, as its closed code, how it ended, how long it took and the release it is for, and a
    // failure's exception type and frames. Never the feed, a path or the exception's message.
    public static JournalEntry UpdateStep(UpdateStepCode step, JournalOutcome outcome, TimeSpan took, string? version, Exception? failure = null) =>
        JournalContract.Draft(JournalKind.UpdateStep, outcome, (int)step, JournalContract.IsVersion(version) ? version : null, Millis(took),
            exception: failure is null ? null : ExceptionShape.Project(failure));

    // A message's delivery reaching a stage (#737 S3): queued, typed, confirmed (Ok) or left unconfirmed (TimedOut),
    // with its lane and reason as the code and how long since it was accepted. Never the session, sender or text.
    public static JournalEntry DeliveryStage(JournalStageName stage, JournalOutcome outcome, DeliveryLaneCode lane, DeliveryReasonCode reason, TimeSpan? took)
    {
        var ms = took is { } t ? Math.Max(0, Millis(t)) : (long?)null;
        return JournalContract.Draft(JournalKind.DeliveryStage, outcome, DeliveryCode(lane, reason), durationMs: ms,
            stages: [new JournalStage(stage, ms ?? 0)]);
    }

    // A message refused (Refused) or given up (Cancelled): its lane and closed reason, and how long it had waited.
    public static JournalEntry DeliveryRefused(JournalOutcome outcome, DeliveryLaneCode lane, DeliveryReasonCode reason, TimeSpan? took) =>
        JournalContract.Draft(JournalKind.DeliveryRefused, outcome, DeliveryCode(lane, reason), durationMs: took is { } t ? Math.Max(0, Millis(t)) : null);

    static int DeliveryCode(DeliveryLaneCode lane, DeliveryReasonCode reason) => (int)lane * 100 + (int)reason;

    // An assembly's release, as its informational version without build metadata; null when it
    // has none the journal can keep.
    public static string? Version(Assembly assembly)
    {
        var v = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];
        return JournalContract.IsVersion(v) ? v : null;
    }
}

// #742: the host's crash records the app offers on its next launch: an unhandled exception, or a serve loop an exception
// ended. The newest Max, none older than Within or from the future, each as JournalCodec writes it.
public static class HostCrashes
{
    public const int Max = 3;
    public static readonly TimeSpan Within = TimeSpan.FromDays(7);

    // The fatal handler's record: on the thread pool, waited for at most bound (2 s), so a journal stuck (its gate held by
    // the very code that failed, or its file) never holds the dying process. Never throws. False when it did not finish.
    public static bool RecordFatal(IDiagnosticsJournal journal, object? thrown, string? version, TimeSpan? bound = null)
    {
        try
        {
            var entry = JournalEvents.Crash(thrown, version);
            return Task.Run(() => journal.Record(entry)).Wait(bound ?? TimeSpan.FromSeconds(2));
        }
        catch (Exception) { return false; }
    }

    public static IReadOnlyList<System.Text.Json.JsonElement> From(IEnumerable<JournalEntry> newestFirst, DateTimeOffset now) =>
        [.. newestFirst
            .Where(e => (e.Kind is JournalKind.UnhandledException or JournalKind.HookFailed || e.Kind == JournalKind.HostStopped && e.Outcome == JournalOutcome.Failed)
                && e.AtUtc <= now && now - e.AtUtc <= Within)
            .Take(Max)
            .Select(e => System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(JournalCodec.Write(e)))];

    // Eng m92: host.crashes reads the journal at most once per Every, however often it is asked; a call inside that
    // answers what the last read found.
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    public static Func<IReadOnlyList<System.Text.Json.JsonElement>> Throttled(Func<IReadOnlyList<System.Text.Json.JsonElement>> read, TimeProvider clock)
    {
        var gate = new object();
        (DateTimeOffset At, IReadOnlyList<System.Text.Json.JsonElement> Records)? last = null;
        return () =>
        {
            lock (gate)
            {
                var now = clock.GetUtcNow();
                if (last is { } l && now - l.At < Every && now >= l.At) { return l.Records; }
                var records = read();
                last = (now, records);
                return records;
            }
        };
    }
}