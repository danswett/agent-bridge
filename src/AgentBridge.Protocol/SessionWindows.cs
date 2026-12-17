namespace AgentBridge.Protocol;

public static class SessionWindows
{
    public const string Show = "session.window.show";
    public const string Capability = "sessions.window.show";
}

public sealed record ShowWindowRequest(string Id);
public sealed record ShowWindowResult(ShowWindowOutcome Outcome, string? Reason = null);

[UnknownAs(Failed)]
public enum ShowWindowOutcome { Shown, Refused, Failed }
