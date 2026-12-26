namespace AgentBridge.Protocol;

// P6a: the client capability gate for Question.Input. A host that offers this takes Approve on an approval that carries Input only
// with AnswerRequest.InputShown naming that exact Input, so an approval goes only from a client that showed the person what it lets
// run. A client that does not render Input (every client before this) can still Deny; its Approve is refused with InputNotShown.
public static class QuestionInputs
{
    public const string Capability = "sessions.approveInput";

    // What a client sends as InputShown: the lower-case hex SHA-256 of the Input's UTF-8 exactly as sent, never normalised (v1-sessions.md vectors).
    public static string Shown(string input) => EscapedApproval.Shown(input);

    public const string NotShown = "this approval carries the call it lets run, which this app does not show: deny it, update the app, or answer at the machine";
    public const string Changed = "the call this approval lets run reads differently now from what was shown; read it again";
}
