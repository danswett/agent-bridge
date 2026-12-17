namespace AgentBridge.Protocol;

// Owner P0 (Dec 14, Chief S53 m8): the person clears a stuck Copilot input box from afar instead of by remote desktop.
// The box's words never leave the machine: a box that is not exactly a parked doorbell answers Confirm with a digest
// and a count, and only a request carrying that digest clears it.
public static class SessionInput
{
    public const string Clear = "session.input.clear";
    public const string Capability = "sessions.input.clear";
}

public sealed record ClearInputRequest(string Id, string? Confirm = null);
public sealed record ClearInputResult(ClearInputOutcome Outcome, string? Reason = null, string? Confirm = null, int? Chars = null);

[UnknownAs(Failed)]
public enum ClearInputOutcome { Cleared, Empty, Confirm, Refused, Failed }
