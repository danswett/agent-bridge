namespace AgentBridge.Host.Delivery;

// The credential a launch hands the agent it starts (design/agent-principals.md §3.3). The token
// has to be in the child's environment before the child exists, and the process it is bound to
// is known only once it has started, so issuing and binding are two steps.
public interface ILaunchCredentials
{
    // A token for the session about to start, or null when none is issued. Never logged. Depth 0 only for a person's session
    // (design/agent-launch-scope.md §4); a caller that does not say gets 1.
    string? Prepare(string session, string launchId, int depth = 1);
    string? PrepareFleet(string session, string launchId) => null;
    // The wider scope a person's launch asked for (the May start agents tick, #2777), or null when unsupported.
    string? PrepareScoped(string session, string launchId, string scope) => null;

    // The launch started: the token now answers only to this process.
    void Bind(string launchId, int processId, DateTimeOffset startedAt);

    // The launch did not start: the token is dead.
    void Abandon(string launchId);

    // A headless launch (H2, Eng ruling Dec 14): Copilot chooses its session's id over ACP after it has started, so the token is issued
    // under the launch's provisional session with a short life to commit, bound to the keeper at spawn (Bind), and answers nothing until the
    // keeper names the session (NameLaunched, once). Null when unsupported.
    string? PrepareHeadless(string provisional, string launchId, int depth) => null;
    bool NameLaunched(string provisional, string session) => false;

    // The headless launch named no session: its unnamed token is dead.
    void AbandonUnnamed(string provisional) { }

    // The keeper named a second, different session: its launch's token is revoked.
    void RevokeLaunch(string launchId) { }
    // Any other end of a launch's credential, with why (a headless session named but never seen registering).
    void RevokeLaunch(string launchId, string why) => RevokeLaunch(launchId);
}
