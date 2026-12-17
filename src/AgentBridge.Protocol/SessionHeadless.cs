namespace AgentBridge.Protocol;

// Convert to headless (inbox-contract §7.6): the person moves a typed Copilot session off its console into a keeper this host
// runs. The host ends the console between turns (/exit) and resumes the session headless in the same folder, with the same model.
// Refused before /exit, the session is untouched; Reason says why either way. Exited says, on a refusal, whether the console had already
// exited (true: the session ended there, so the person must look at it on the machine; false: nothing was typed into it), so a client never
// parses Reason for it; left out when /exit was typed but the console did not exit in time (it may still), and by an older host: unknown.
public static class SessionHeadless
{
    public const string Op = "session.to-headless";
    public const string Capability = "sessions.to-headless";
}

public sealed record ToHeadlessRequest(string Id);
public sealed record ToHeadlessResult(ToHeadlessOutcome Outcome, string? Reason = null, bool? Exited = null);

[UnknownAs(Refused)]
public enum ToHeadlessOutcome { Converted, Refused }
