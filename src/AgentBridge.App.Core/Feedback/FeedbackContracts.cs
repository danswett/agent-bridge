using AgentBridge.Protocol;

namespace AgentBridge.App.Core.Feedback;

// The shared interface of the Windows "Send feedback" flow (#738). S1 (gather and redact) owns it;
// S2 (seal and upload) and S3/S4 (screens, failure states) code against it with fakes.

public static class FeedbackLimits
{
    public const string Schema = "slipgates-feedback.v1";
    public const int MaxNoteChars = 1000;
    // The canonical bytes are what is previewed, sealed and sent. Well under the relay's 8 MiB.
    public const int MaxBundleBytes = 2 * 1024 * 1024;
    public const int MaxScreenshotBytes = 1024 * 1024;
    public const int MaxJournalLines = 200;
    // The app.log window around a report (Eng ruling m266): the lines from LogBefore ahead of it to LogAfter past it, at most MaxJournalLines.
    public static readonly TimeSpan LogBefore = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan LogAfter = TimeSpan.FromSeconds(10);
    // "Include additional diagnostic data" (m266): the log before the report, to these bounds, masked the same way.
    public const int MaxAdditionalLogLines = 2000;
    public const int MaxAdditionalLogBytes = 256 * 1024;
    // Windows Error Reporting records of Slipgates' own programs, newest first, closed fields only (Eng ruling m21).
    public const int MaxWerRecords = 10;
    // Application event-log entries about Slipgates' own programs, newest first, closed fields only (Eng ruling m21).
    public const int MaxEventLogRecords = 10;
    // The newest lines of the update log (Velopack's), masked like the activity log, and the host's newest state lines
    // (HostStateLines), each within both bounds (Eng ruling m266: recent update and host state lines).
    public const int MaxStateLogLines = 200;
    public const int MaxStateLogBytes = 64 * 1024;
    public const int MaxCrashRecords = 5;
    // The diagnostics journal's records (#737): the newest, within both bounds.
    public const int MaxDiagnosticsEntries = 200;
    public const int MaxDiagnosticsBytes = 64 * 1024;
    public const int MaxSessionTurns = 20;
    public const int MaxTurnChars = 2000;
    public static readonly TimeSpan GatherTimeout = TimeSpan.FromSeconds(10);
}

// One row of the review screen's "What's included" list, in the order it appears in the bundle.
public sealed record FeedbackItem(string Id, string Label, string Summary, long Bytes, bool Optional);

// The exact bundle. CanonicalBytes is UTF-8 JSON without a byte order mark, two-space indented,
// properties in a fixed order, LF line ends; the preview shows Text and S2 seals CanonicalBytes,
// so what the person read is byte for byte what is sent.
public sealed class FeedbackBundle
{
    readonly byte[] bytes;

    public FeedbackBundle(byte[] canonicalBytes, byte[] bundleId, DateTimeOffset createdAt, IReadOnlyList<FeedbackItem> items)
    {
        if (bundleId.Length != 16) { throw new ArgumentException("A bundle id is 16 bytes.", nameof(bundleId)); }
        bytes = (byte[])canonicalBytes.Clone();
        BundleId = (byte[])bundleId.Clone();
        CreatedAt = createdAt;
        Items = items;
    }

    // The 16 raw random bytes the envelope binds as associated data; base64url in the JSON.
    public byte[] BundleId { get; }
    public DateTimeOffset CreatedAt { get; }
    public IReadOnlyList<FeedbackItem> Items { get; }
    public int Length => bytes.Length;
    public ReadOnlyMemory<byte> CanonicalBytes => bytes;
    public string Text => System.Text.Encoding.UTF8.GetString(bytes);
}

// Typed progress for the gathering state; the screen shows these and nothing else.
public enum FeedbackGatherStage { Versions, Agents, Config, Journal, Crashes, Screenshot, SessionTurns, Done }

// Only allow-listed structured fields from Run are exported; legacy raw inputs are never sent.
public sealed record FeedbackRecovery(PreviousRun Run, string Machine, string? SessionId, IReadOnlyList<string> LastLogLines);

// What the person chose on the review screen. Everything optional is off by default.
public sealed record FeedbackRequest
{
    public string Note { get; init; } = "";
    public FeedbackRecovery? Recovery { get; init; }
    // PNG bytes the person attached; null for none.
    public byte[]? ScreenshotPng { get; init; }
    // The one session whose last turns are attached; null (the default) sends none.
    public string? SessionTurnsFor { get; init; }
    // When the person asked to report (Eng ruling m266): the report's time and its log window's anchor. Null: when it gathers.
    public DateTimeOffset? ReportedAt { get; init; }
    // "Include additional diagnostic data" (Eng ruling m266); off by default.
    public bool IncludeAdditional { get; init; }
}

public enum FeedbackRefusalReason
{
    NoteTooLong,
    ScreenshotTooLarge,
    ScreenshotNotPng,
    SessionNotFound,
    BundleTooLarge,
    // The session source failed (as opposed to the session not existing); appended so existing values keep their order.
    SessionUnavailable,
    RecoveryUnavailable,
    // The masking could not run on the log (Eng ruling m266: fail closed); nothing is sent.
    RedactionFailed,
}

// A source that cannot be read leaves its item out and the bundle says "unavailable", so gathering
// does not fail for it. Cancellation and the overall timeout are the only exceptions the caller sees.
public abstract record FeedbackGatherResult
{
    public sealed record Ready(FeedbackBundle Bundle) : FeedbackGatherResult;
    public sealed record Refused(FeedbackRefusalReason Reason) : FeedbackGatherResult;
}

public interface IFeedbackBundleSource
{
    // Bounded by FeedbackLimits.GatherTimeout (TimeoutException) and FeedbackLimits.MaxBundleBytes (Refused.BundleTooLarge).
    Task<FeedbackGatherResult> GatherAsync(FeedbackRequest request, IProgress<FeedbackGatherStage>? progress, CancellationToken cancellationToken);
}

public enum FeedbackFailureReason
{
    Offline,
    Unreachable,
    RateLimited,
    Quota,
    Unavailable,
    Disabled,
    BadRequest,
    UploadRejected,
    KeyUnavailable,
    Cancelled,
    Unconfirmed,
}

public enum FeedbackRetry { Now, AfterDelay, WhenOnline, Never }

public enum FeedbackSendRefusal { NotSignedIn, NoKey, Empty }

public abstract record FeedbackSendResult
{
    public sealed record Sent(DateTimeOffset At) : FeedbackSendResult;
    // Retry says what the Retry button does; After is set only for AfterDelay.
    public sealed record Failed(FeedbackFailureReason Reason, FeedbackRetry Retry, TimeSpan? After = null) : FeedbackSendResult;
    public sealed record TooLarge(long Bytes, long Max) : FeedbackSendResult;
    public sealed record Refused(FeedbackSendRefusal Reason) : FeedbackSendResult;
}

// S2 implements this: seal CanonicalBytes (v1 envelope) and upload write-only to the relay.
public interface IFeedbackSender
{
    Task<FeedbackSendResult> SendAsync(FeedbackBundle bundle, CancellationToken cancellationToken);
}

// What the gatherer reads. Small seams, so the gatherer is testable and the app wires the real
// app info, host config and agents, journal, crash files and sessions.
public sealed record FeedbackEnvironment(
    string AppVersion,
    string Channel,
    string OsDescription,
    string Architecture,
    int ProtocolVersion,
    IReadOnlyList<string> HostVersions);

public sealed record FeedbackAgent(string Name, string? Version);

public sealed record FeedbackSessionTurn(string Role, string Text, DateTimeOffset At);

public interface IFeedbackSources
{
    FeedbackEnvironment Environment();
    Task<IReadOnlyList<FeedbackAgent>> DetectAgentsAsync(CancellationToken cancellationToken);
    // Raw config key/value pairs; the gatherer allow-lists and redacts.
    Task<IReadOnlyDictionary<string, string>> ConfigAsync(CancellationToken cancellationToken);
    // Newest last. Raw lines; the gatherer redacts and bounds them.
    Task<IReadOnlyList<string>> JournalTailAsync(int maxLines, CancellationToken cancellationToken);
    // Newest first. Raw crash text; the gatherer redacts and bounds it.
    Task<IReadOnlyList<string>> CrashRecordsAsync(int max, CancellationToken cancellationToken);
    // Last turns of one session, newest last; null when the session is unknown.
    Task<IReadOnlyList<FeedbackSessionTurn>?> SessionTurnsAsync(string sessionId, int max, CancellationToken cancellationToken);
    // The log around a report made at `at` (Eng ruling m266), newest last, and its newest last-state line. Raw; the gatherer masks it.
    // Wide: everything before it too, to MaxAdditionalLogLines, for "Include additional diagnostic data".
    async Task<FeedbackLogWindow?> LogWindowAsync(DateTimeOffset at, bool wide, CancellationToken cancellationToken) =>
        new(await JournalTailAsync(wide ? FeedbackLimits.MaxAdditionalLogLines : FeedbackLimits.MaxJournalLines, cancellationToken), null);
    // The diagnostics journal (#737), newest first: closed records only, no text. Null when there is none to read.
    Task<FeedbackDiagnostics?> DiagnosticsAsync(int max, CancellationToken cancellationToken) => Task.FromResult<FeedbackDiagnostics?>(null);
    // Report.wer texts of Slipgates' own programs (WerReport.OwnPrograms), newest first. Raw; the gatherer keeps closed fields
    // (WerReport.Fields). Null when there is nowhere to read them; ends with FeedbackBundleSource.WerUnreadable when some
    // report of ours could not be read.
    Task<IReadOnlyList<string>?> WerRecordsAsync(int max, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>?>(null);
    // Application event-log entries (event XML) about Slipgates' own programs, newest first. Raw; the gatherer keeps closed
    // fields (EventLogReport.Fields). Null when the log cannot be read.
    Task<IReadOnlyList<string>?> EventLogRecordsAsync(int max, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>?>(null);
    // The end of the update log and of the host's log. Raw and uncut by lines, so the gatherer masks every entry with what
    // came before it in view before it keeps the newest. Null when there is no log to read.
    Task<FeedbackLogTail?> UpdateLogAsync(CancellationToken cancellationToken) => Task.FromResult<FeedbackLogTail?>(null);
    Task<FeedbackLogTail?> HostLogAsync(CancellationToken cancellationToken) => Task.FromResult<FeedbackLogTail?>(null);
}

// Records read, newest first, and how many more the journal kept beyond what was read.
public sealed record FeedbackDiagnostics(IReadOnlyList<JournalEntry> Entries, int Omitted);

public sealed record FeedbackLogWindow(IReadOnlyList<string> Lines, string? LastState);

// A log's whole lines, oldest first; StartsInside when the read began inside the file, so the entry the first line belongs
// to, or the one before it, was not read.
public sealed record FeedbackLogTail(IReadOnlyList<string> Lines, bool StartsInside);
