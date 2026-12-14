using AgentBridge.Host.Core.Updates;

namespace AgentBridge.App.Core;

// U5 of #6367 (no-restart-update-architecture.md section 5 step 1, "Gates"): what an update's admission checks besides the
// durable records. The halt policy (halt-policy-without-github-api.md) gates admission, never staging: a release a verified
// policy halts is refused, even when that policy is no longer fresh; without a fresh verified policy nothing is admitted,
// as an unasked install holds (AutoUpdater.PolicyHold). A person's confirmed exception for one machine is a later slice.
public static class AdmissionGates
{
    public static string? Halt(HaltPolicySnapshot policy, string release) =>
        policy.Policy?.Halted.Contains(release, StringComparer.Ordinal) == true ? "release-halted"
        : policy is not { Fresh: true, Policy: not null } ? "halt-policy-unavailable"
        : null;
}
