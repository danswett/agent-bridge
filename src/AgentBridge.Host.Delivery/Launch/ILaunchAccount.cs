namespace AgentBridge.Host.Delivery;

// What a Copilot launch may start with (#1518): the token to hand the child, or the plain reason
// it may not start. Exactly one of the two is set.
public sealed record LaunchAccount(string? Token, string? Refusal)
{
    public static LaunchAccount Allowed(string token) => new(token, null);
    public static LaunchAccount Refuse(string reason) => new(null, reason);
}

// Settles, before anything is created for a Copilot launch, which account the child will spend.
// The Copilot CLI picks a stored login when it is given no token, and the stored danswett login is
// out of premium quota, so a launch that inherited whatever the host's process had was refused
// by GitHub or spent the wrong account. Never a fallback: no token, no launch.
public interface ILaunchAccount
{
    // expectedLogin is launch.copilotAccount; null asks only for a valid token with quota.
    Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken);

    // A named token's value (launch.tokens), read from the credential store at launch: the same identity check, its reasons naming
    // the token, never the value. A checker that cannot check one refuses.
    Task<LaunchAccount> CheckTokenAsync(string name, string token, string? expectedLogin, CancellationToken cancellationToken) =>
        Task.FromResult(LaunchAccount.Refuse($"this host cannot check the named token '{Launch.AgentToken.LogName(name)}', so no Copilot session was started"));

    // auth is launch.copilotAuth (#6893): which credential the child spends.
    Task<LaunchAccount> CheckAsync(string? expectedLogin, CopilotAuth auth, CancellationToken cancellationToken) => CheckAsync(expectedLogin, cancellationToken);
}

// launch.copilotAuth (#6893): Auto spends COPILOT_GITHUB_TOKEN when it is set and the Copilot CLI's own
// sign-in when it is not; Pat and Cli each spend only the one. Either is checked the same way and handed
// to the child as COPILOT_GITHUB_TOKEN. A token that is set but fails never switches to the sign-in.
public enum CopilotAuth { Auto, Pat, Cli }
