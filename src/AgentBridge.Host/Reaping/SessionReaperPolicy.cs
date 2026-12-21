using System.Text.RegularExpressions;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Reaping;

public enum ReaperRole { Builder, Reviewer }
public enum ReaperVerdict { Clean, NotClean }
public sealed record ReaperGit(bool? Clean, bool? Published, bool? Contained, bool? MidOperation,
    string? Head, string? Remote, int? Unpushed, int? StashCount);
public sealed record ReaperSession(string Id, string Name, string Machine)
{
    public ReaperRole? Role { get; init; }
    public string? State { get; init; }
    public DateTimeOffset? At { get; init; }
    public DateTimeOffset? IdleSince { get; init; }
    public int? RunningTools { get; init; }
    public bool? AskingQuestion { get; init; }
    public bool? Held { get; init; }
    public bool? Private { get; init; }
    public bool? Keep { get; init; }
    public bool? OpenOwnedPr { get; init; }
    public bool? WorkComplete { get; init; }
    public ReaperVerdict? Verdict { get; init; }
    public DateTimeOffset? VerdictAt { get; init; }
    public ReaperGit? Git { get; init; }
}
public sealed record ReaperSnapshot(string Machine, DateTimeOffset At, bool Complete, bool? IsVm,
    bool? OwnerLaptop, IReadOnlyList<ReaperSession> Sessions);
public sealed record ReaperDecision(string Id, string Name, string Machine, ReaperRole? Role, bool Eligible, string Reason);

public static class SessionReaperPolicy
{
    static readonly TimeSpan BuilderIdle = TimeSpan.FromMinutes(30), ReviewerIdle = TimeSpan.FromMinutes(60),
        NotCleanAge = TimeSpan.FromMinutes(60);

    public static bool Fresh(DateTimeOffset? at, DateTimeOffset now) =>
        at is { Offset: var offset } stamp && offset == TimeSpan.Zero && stamp <= now && now - stamp <= TimeSpan.FromSeconds(90);

    // IDs only (#4745): a name is not an identity, so no name protects a session, makes one eligible or tells two apart.
    // A list that was not read, or cannot be read as session ids, keeps every session:
    // skipping it would end a session it was meant to keep. A listed protected name cannot be honoured by id, so it too
    // keeps every session rather than being dropped in silence.
    public static IReadOnlyList<ReaperDecision> Plan(ReaperSnapshot snapshot, DateTimeOffset now,
        IReadOnlyList<string>? protectedIds, IReadOnlyList<string>? protectedNames, IReadOnlyList<string>? reserved)
    {
        var unread = protectedIds?.All(IsId) != true ? "protected session ids unreadable"
            : reserved?.All(IsId) != true ? "recorded stop intents unreadable"
            : protectedNames is not { Count: 0 } ? "protectedNames must be read and empty; list session ids in protectedIds"
            : null;
        var sessions = snapshot.Sessions ?? [];
        var rows = sessions.Where(row => row.Machine == snapshot.Machine).Select(row =>
        {
            var reason = Reason(row, snapshot, now);
            if (sessions.Count(other => Same(other.Id, row.Id)) != 1) { reason = "ambiguous identity"; }
            if (protectedIds?.Any(id => Same(id, row.Id)) == true) { reason = "explicit preservation"; }
            if (reserved?.Any(id => Same(id, row.Id)) == true) { reason = "local stop intent already recorded; never retry"; }
            reason = unread ?? reason;
            return new ReaperDecision(row.Id, row.Name, row.Machine, row.Role, reason == "eligible", reason);
        }).ToArray();
        var reserve = rows.Where(row => row.Eligible && row.Role == ReaperRole.Reviewer).OrderBy(row => row.Id, StringComparer.Ordinal).FirstOrDefault();
        return rows.Select(row => row == reserve ? row with { Eligible = false, Reason = "local reviewer reserve (one)" } : row).ToArray();
    }

    // The earliest later moment at which the passage of time alone can change a reason in this snapshot: a recorded
    // idle or verdict time being reached or crossing its threshold. Anything else changes only with new evidence.
    public static DateTimeOffset? NextDue(ReaperSnapshot snapshot, DateTimeOffset now) =>
        (snapshot.Sessions ?? []).SelectMany(Deadlines).Where(at => at > now).Select(at => (DateTimeOffset?)at).Min();

    static IEnumerable<DateTimeOffset> Deadlines(ReaperSession row)
    {
        if (row.IdleSince is { Offset: var offset } idle && offset == TimeSpan.Zero)
        {
            yield return idle;
            yield return idle + BuilderIdle;
            yield return idle + ReviewerIdle;
        }
        if (row.VerdictAt is { Offset: var zone } verdict && zone == TimeSpan.Zero)
        {
            yield return verdict;
            yield return verdict + NotCleanAge;
        }
    }

    static string Reason(ReaperSession row, ReaperSnapshot snapshot, DateTimeOffset now)
    {
        if (!snapshot.Complete || !Fresh(snapshot.At, now)) { return "unknown or stale discovery"; }
        if (!IsId(row.Id) || string.IsNullOrWhiteSpace(row.Machine) || row.Machine.Any(char.IsControl)) { return "unknown identity"; }
        if (row.Role is not (ReaperRole.Builder or ReaperRole.Reviewer)) { return "protected or unknown role"; }
        if (snapshot.IsVm != true || snapshot.OwnerLaptop != false) { return "protected or unknown host"; }
        if (row.State != "idle" || !Fresh(row.At, now)) { return "not freshly idle"; }
        if (row.RunningTools != 0) { return "running or unknown tools"; }
        if (row.AskingQuestion != false) { return "question or unknown question state"; }
        if (row.Held != false || row.Private != false || row.Keep != false) { return "protected or unknown custody"; }
        if (row.OpenOwnedPr != false || row.WorkComplete != true) { return "work or PR state unproved"; }
        if (row.IdleSince is not { Offset: var offset } idle || offset != TimeSpan.Zero || idle > now)
            return "unknown idle timestamp";
        if (now - idle < (row.Role == ReaperRole.Reviewer ? ReviewerIdle : BuilderIdle)) { return "idle threshold"; }
        if (row.Role == ReaperRole.Reviewer)
        {
            if (row.Verdict is not (ReaperVerdict.Clean or ReaperVerdict.NotClean) || row.VerdictAt is not { Offset: var zone } verdict
                || zone != TimeSpan.Zero || verdict > now || (row.Verdict == ReaperVerdict.NotClean && now - verdict < NotCleanAge))
                return "verdict threshold or unknown";
        }
        else if (row.Git is not { Clean: true, Published: true, Contained: true, MidOperation: false, Unpushed: 0, StashCount: 0 } git
            || !Hash(git.Head) || !Hash(git.Remote)) { return "git containment or cleanliness unproved"; }
        return "eligible";
    }

    // A whole session id in either letter case; Same compares two the same way, so a listed id matches however it was typed.
    static bool IsId(string? value) => FleetSessionId.IsCanonical(value?.ToLowerInvariant())
        && value != Guid.Empty.ToString("D");

    static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // Roster cut 16b: whether a session is protected, as Plan would read it; null when Plan reads the list as unread (it then keeps
    // every session, so no single answer is published).
    internal static bool? Protected(IReadOnlyList<string>? protectedIds, IReadOnlyList<string>? protectedNames, string session) =>
        protectedIds?.All(IsId) != true || protectedNames is not { Count: 0 } ? null : protectedIds.Any(id => Same(id, session));

    static bool Hash(string? value) => value is not null && Regex.IsMatch(value, @"\A(?:[a-f0-9]{40}|[a-f0-9]{64})\z");
}
