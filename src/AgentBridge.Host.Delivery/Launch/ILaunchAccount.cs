namespace AgentBridge.Host.Delivery;

// What a Copilot launch may start with (#1518): the token to hand the child, or the plain reason
// it may not start. Exactly one of the two is set.
public sealed record LaunchAccount(string? Token, string? Refusal)
{
    // Allowed on the Copilot CLI's own sign-in (#6893): no token is handed over, and none in the environment is inherited.
    public bool CliSignIn { get; init; }
    public static LaunchAccount Allowed(string token) => new(token, null);
    public static LaunchAccount SignedIn() => new(null, null) { CliSignIn = true };
    public static LaunchAccount Refuse(string reason) => new(null, reason);

    // Every variable the Copilot CLI would spend before its own sign-in.
    public static readonly string[] CliTokenVariables = [CopilotLaunchAccount.Variable, "GH_TOKEN", "GITHUB_TOKEN"];

    // The child's environment for this account: the token as COPILOT_GITHUB_TOKEN, or on the CLI's sign-in each of those
    // variables removed, so the CLI can never pick up a login (the stored danswett one) from the environment.
    public void Hand(IDictionary<string, string?> environment)
    {
        if (Token is not null) { environment[CopilotLaunchAccount.Variable] = Token; }
        else if (CliSignIn) { foreach (var name in CliTokenVariables) { environment[name] = null; } }
    }
}

// Settles, before anything is created for a Copilot launch, which account the child will spend.
// The Copilot CLI picks a stored login when it is given no token, and the stored danswett login is
// out of premium quota, so a launch that inherited whatever the host's process had was refused
// by GitHub or spent the wrong account. The account is always settled here, never left to the environment.
public interface ILaunchAccount
{
    // expectedLogin is launch.copilotAccount; null asks only for a valid token with quota.
    Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken);

    // auth is launch.copilotAuth (#6893): which credential the child spends.
    Task<LaunchAccount> CheckAsync(string? expectedLogin, CopilotAuth auth, CancellationToken cancellationToken) => CheckAsync(expectedLogin, cancellationToken);
}

// launch.copilotAuth (#6893): Auto spends COPILOT_GITHUB_TOKEN when it is set and the Copilot CLI's own
// sign-in when it is not; Pat and Cli each spend only the one. A token that is set but fails never
// switches to the sign-in, and the sign-in's token is never read by the host.
public enum CopilotAuth { Auto, Pat, Cli }
