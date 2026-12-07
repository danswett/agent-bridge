using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

internal sealed record WorkingIntakeObservation(Session Session, SessionProcess? Process, Version? ProviderVersion,
    IReadOnlyList<string>? Rows, long ReadStarted, bool? ProtectedInput, bool? Parked, bool? Typing, bool? SourceStable);
internal sealed record WorkingIntakeTarget(string Session, SessionProcess Process, Version ProviderVersion);
internal sealed record WorkingIntakeDecision(WorkingIntakeTarget? Candidate, string Reason);

// Source-only readiness, not an intake grant, a submit plan or evidence of consumption.
internal sealed class WorkingIntakeSelector(TimeProvider time, bool enabled = false)
{
    public WorkingIntakeDecision Select(WorkingIntakeObservation observed)
    {
        if (!enabled) { return new(null, "disabled"); }
        var session = observed.Session;
        if (session.Agent != AgentKind.Copilot || observed.ProviderVersion != new Version(1, 0, 121) ||
            session.Status != SessionStatus.Working)
        { return new(null, "providerBusyNoIntake"); }
        if (observed.SourceStable != true || !Guid.TryParseExact(session.Id, "D", out _) ||
            observed.Process is not { Id: > 0, StartedAt: not null } process || session.ProcessId != process.Id)
        { return new(null, "targetUnproven"); }
        if (session.Question is not null || observed.ProtectedInput != false || observed.Parked != false || observed.Typing != false)
        { return new(null, "protectedInput"); }
        var age = time.GetElapsedTime(observed.ReadStarted);
        if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(3) || observed.Rows is null)
        { return new(null, "screenUnreadable"); }
        var screen = SubmitGuard.ReadCopilot(observed.Rows);
        if (screen.Box is null)
        { return new(null, screen.Empty == false ? "composerNotEmpty" : "screenUnreadable"); }
        if (screen.State is not { Working: true })
        { return new(null, "providerBusyNoIntake"); }
        return new(new(session.Id, process, observed.ProviderVersion), "copilotInbox");
    }
}
