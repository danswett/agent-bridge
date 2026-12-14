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

    // A headless launch (H2): Copilot chooses its session's id over ACP after it has started, so the token is issued (Prepare) under the
    // launch's own key, a provisional session, and answers nobody while unbound. When the keeper names the session, in one step it takes
    // that session (any other credential of it is revoked) and is bound to the session's registered process. False when there was none.
    bool NameLaunched(string provisional, string session, int processId, DateTimeOffset startedAt) => false;

    // The headless launch named no session: its unnamed token is dead.
    void AbandonUnnamed(string provisional) { }
}
