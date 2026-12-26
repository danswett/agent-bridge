using AgentBridge.Host.Reaping;
using AgentBridge.Transport;

namespace AgentBridge.Host.Supervision;

internal enum SupervisorActionKind { End, Recover, Probe, NotifySession, NotifyBacklog }
internal enum SupervisorActionOutcome { Refused, Requested, Verified, Unknown }
internal sealed record SupervisorActionIntent(Guid Request, SessionHealthIdentity Target, SupervisorActionKind Kind);
internal sealed record SupervisorActionResult(SupervisorActionOutcome Outcome, string Reason, bool ReceiptWritten);

// A future native implementation must revalidate currentness, exact process, protection, launch provenance,
// scope, grants and kill epoch, and durably reconcile Request before effects. The switch supplies no authority.
internal interface ISupervisorActionBoundary
{
    Task<SupervisorActionOutcome> ExecuteAsync(SupervisorActionIntent intent, CancellationToken ct);
}

internal sealed class SupervisorActionAdapter
{
    readonly Func<SessionReaperSettings> settings;
    readonly Func<AgentAuditEntry, bool> append;
    readonly Action<string> log;
    readonly ISupervisorActionBoundary? boundary;

    internal SupervisorActionAdapter(Func<SessionReaperSettings> settings, AgentAuditLog audit,
        Action<string> log, ISupervisorActionBoundary? boundary = null)
        : this(settings, entry => audit.Append(entry), log, boundary) { }

    internal SupervisorActionAdapter(Func<SessionReaperSettings> settings, Func<AgentAuditEntry, bool> append,
        Action<string> log, ISupervisorActionBoundary? boundary = null)
    {
        this.settings = settings;
        // Match AgentAuditLog's failure contract even when callbacks are supplied directly.
        this.append = entry => { try { return append(entry); } catch (Exception) { return false; } };
        // Diagnostics must not change an audited result or hide the original exception.
        this.log = message => { try { log(message); } catch (Exception) { } };
        this.boundary = boundary;
    }

    internal async Task<SupervisorActionResult> ExecuteAsync(SupervisorActionIntent intent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(intent);
        SessionReaperSettings config;
        try { config = settings(); }
        catch
        {
            Finish(SupervisorActionOutcome.Refused, "settings-unavailable");
            throw;
        }
        if (!config.SupervisorActions)
        {
            log("supervisor action: refused (disabled)");
            return new(SupervisorActionOutcome.Refused, "disabled", false);
        }
        if (!Valid(intent)) return Finish(SupervisorActionOutcome.Refused, "invalid-intent");
        if (boundary is null) return Finish(SupervisorActionOutcome.Refused, "boundary-unavailable");
        if (!Write("attempted", "intent")) return Unavailable(SupervisorActionOutcome.Refused);
        // A switch turned off while the attempt was audited still refuses, under the same request.
        try { config = settings(); }
        catch
        {
            Finish(SupervisorActionOutcome.Refused, "settings-unavailable");
            throw;
        }
        if (!config.SupervisorActions) return Finish(SupervisorActionOutcome.Refused, "disabled");
        SupervisorActionOutcome outcome;
        try
        {
            ct.ThrowIfCancellationRequested();
            outcome = await boundary.ExecuteAsync(intent, ct);
        }
        catch
        {
            // Dispatch may have happened. Preserve the uncertainty and the original exception; never retry.
            Finish(SupervisorActionOutcome.Unknown, "boundary-incomplete", terminal: true);
            throw;
        }
        return Enum.IsDefined(outcome) ? Finish(outcome, "boundary-result", terminal: true)
            : Finish(SupervisorActionOutcome.Unknown, "invalid-boundary-result", terminal: true);

        bool Write(string outcome, string reason) => append(new("local", intent.Request.ToString(),
            "supervisor:local", [], Action(intent.Kind),
            Guid.TryParse(intent.Target?.Session, out var target) && target != Guid.Empty ? target.ToString() : "unknown",
            outcome, reason));
        SupervisorActionResult Unavailable(SupervisorActionOutcome outcome)
        {
            log("supervisor action: audit-unavailable; no successful action receipt");
            return new(outcome, "audit-unavailable", false);
        }
        SupervisorActionResult Finish(SupervisorActionOutcome outcome, string reason, bool terminal = false)
        {
            if (!Write(outcome.ToString().ToLowerInvariant(), reason))
                return Unavailable(terminal ? SupervisorActionOutcome.Unknown : SupervisorActionOutcome.Refused);
            log($"supervisor action: {outcome.ToString().ToLowerInvariant()} ({reason})");
            return new(outcome, reason, true);
        }
    }

    static bool Valid(SupervisorActionIntent intent) => intent.Request != Guid.Empty && Enum.IsDefined(intent.Kind)
        && intent.Target is { HostRun: var hostRun, Launch: var launch, Process: { Id: > 0, StartedAt: { } at } } target
        && hostRun != Guid.Empty && launch != Guid.Empty && ProfileFolders.IsValidProfile(target.Profile)
        && (Guid.TryParseExact(target.Session, "D", out var session) || Guid.TryParseExact(target.Session, "N", out session))
        && session != Guid.Empty && at != default && at.Offset == TimeSpan.Zero;

    static string Action(SupervisorActionKind kind) => kind switch
    {
        SupervisorActionKind.End => "supervisor.end", SupervisorActionKind.Recover => "supervisor.recover",
        SupervisorActionKind.Probe => "supervisor.probe", SupervisorActionKind.NotifySession => "supervisor.notify",
        SupervisorActionKind.NotifyBacklog => "supervisor.notify-backlog",
        _ => "supervisor.invalid",
    };
}
