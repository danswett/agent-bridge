using System.Text.Json;
using AgentBridge.Host.Core.Usage;

namespace AgentBridge.Host.Delivery;

// The check behind ILaunchAccount: reads COPILOT_GITHUB_TOKEN from the user-level environment
// (the host's own process environment may predate it: Windows Terminal tabs started weeks ago
// have none), then asks GitHub with that same token who it is and whether it has quota. The
// decision is on the data returned; the only clock is the HTTP client's own last-resort timeout,
// reported as a fault, never as an answer (#1511). The token is never logged or put in a reason:
// only its length and the account's login are. signedIn is the CLI's own /login and its stored token
// (CopilotCredentials.StoredSignIn), checked the same way and handed to the child as the same variable,
// so whatever GH_TOKEN or gh holds never picks the account.
public sealed class CopilotLaunchAccount(IUsageHttp http, Func<string?>? readToken = null, Action<string>? log = null,
    Func<(string Login, string? Token)?>? signedIn = null) : ILaunchAccount
{
    public const string Variable = "COPILOT_GITHUB_TOKEN";

    static readonly Uri Who = new("https://api.github.com/user");
    static readonly Uri Quota = new("https://api.github.com/copilot_internal/user");

    readonly Func<string?> read = readToken ?? UserToken;
    readonly Action<string> say = log ?? (_ => { });
    readonly Func<(string Login, string? Token)?> cli = signedIn ?? (() => null);
    const string Cli = "the Copilot CLI's sign-in";

    // The user-level value on Windows, where it is stored; elsewhere the environment is all there is.
    public static string? UserToken() =>
        OperatingSystem.IsWindows()
            ? Environment.GetEnvironmentVariable(Variable, EnvironmentVariableTarget.User)
            : Environment.GetEnvironmentVariable(Variable);

    public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken) => CheckAsync(expectedLogin, CopilotAuth.Pat, cancellationToken);

    public Task<LaunchAccount> CheckAsync(string? expectedLogin, CopilotAuth auth, CancellationToken cancellationToken)
    {
        var token = read()?.Trim();
        if (auth == CopilotAuth.Pat || auth == CopilotAuth.Auto && !string.IsNullOrEmpty(token))
        {
            if (string.IsNullOrEmpty(token))
            {
                return Task.FromResult(LaunchAccount.Refuse($"{Variable} is not set in this user's environment and launch.copilotAuth is pat, so no Copilot session was started; set it, or set launch.copilotAuth to auto to use the Copilot CLI's sign-in"));
            }
            if (!CopilotCredentials.LooksLikeToken(token))
            {
                return Task.FromResult(LaunchAccount.Refuse($"{Variable} in this user's environment is not a token ({token.Length} characters), so no Copilot session was started"));
            }
            return Verify(token, Variable, expectedLogin, cancellationToken);
        }
        if (cli() is not var (login, stored))
        {
            return Task.FromResult(LaunchAccount.Refuse(auth == CopilotAuth.Cli
                ? "the Copilot CLI is not signed in on this machine, so no Copilot session was started; run copilot and sign in with /login"
                : $"there is no Copilot account to launch with: {Variable} is not set and the Copilot CLI is not signed in, so no Copilot session was started; run copilot and sign in with /login, or set {Variable} to a token"));
        }
        if (stored is null)
        {
            return Task.FromResult(LaunchAccount.Refuse($"the Copilot CLI is signed in as {login}, but its stored sign-in cannot be read here, so no Copilot session was started; set {Variable} to a token instead"));
        }
        return Verify(stored, Cli, expectedLogin, cancellationToken);
    }

    async Task<LaunchAccount> Verify(string token, string source, string? expectedLogin, CancellationToken cancellationToken)
    {
        var headers = new KeyValuePair<string, string>[]
        {
            new("Authorization", $"token {token}"), new("Accept", "application/json"), new("User-Agent", "agent-bridge"),
        };

        var (user, problem) = await Get(Who, headers, source, cancellationToken);
        if (problem is not null) { return LaunchAccount.Refuse(problem); }
        string? login;
        try { login = user!.RootElement.ValueKind == JsonValueKind.Object && user.RootElement.TryGetProperty("login", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null; }
        finally { user!.Dispose(); }
        if (string.IsNullOrEmpty(login)) { return LaunchAccount.Refuse("could not check the account: GitHub did not say whose token this is; no Copilot session was started"); }
        if (expectedLogin is { Length: > 0 } && !string.Equals(login, expectedLogin, StringComparison.OrdinalIgnoreCase))
        {
            return LaunchAccount.Refuse($"{source} belongs to {login}, not the account this host is set to launch with ({expectedLogin}); no Copilot session was started");
        }

        // A quota reading never refuses a launch (owner P0, Dec 13): none left, unreadable or not reported is logged and the
        // launch goes ahead; the agent itself answers a premium request the account cannot make. Identity still refuses above.
        var (quota, quotaProblem) = await Get(Quota, headers, source, cancellationToken);
        string note;
        if (quotaProblem is not null) { note = ", quota could not be read"; }
        else
        {
            using (quota)
            {
                var remaining = Remaining(quota!.RootElement, out var unlimited);
                note = unlimited ? ", premium interactions unlimited" : remaining is null ? ", quota not reported"
                    : remaining <= 0 ? ", no premium interactions left this month (launching anyway)" : "";
            }
        }
        say($"launch: Copilot account {login} from {source} (token {token.Length} characters){note}");
        return LaunchAccount.Allowed(token);
    }

    // null when GitHub reported no figure: unknown is not zero.
    static double? Remaining(JsonElement response, out bool unlimited)
    {
        unlimited = false;
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("quota_snapshots", out var snapshots) || snapshots.ValueKind != JsonValueKind.Object
            || !snapshots.TryGetProperty("premium_interactions", out var premium) || premium.ValueKind != JsonValueKind.Object) { return null; }
        unlimited = premium.TryGetProperty("unlimited", out var u) && u.ValueKind == JsonValueKind.True;
        return premium.TryGetProperty("remaining", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;
    }

    async Task<(JsonDocument? Body, string? Problem)> Get(Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers, string source, CancellationToken cancellationToken)
    {
        UsageHttpResponse response;
        try { response = await http.GetAsync(uri, headers, cancellationToken); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            // Never the exception's text: a client's message can name what was sent.
            return (null, $"could not check the account: {(e is TaskCanceledException ? "the request to GitHub timed out" : "GitHub could not be reached")}; no Copilot session was started");
        }
        if (response.Status is 401 or 403)
        {
            return (null, $"GitHub refused {source} ({response.Status}): it is expired or revoked, or the account has no Copilot access; no Copilot session was started");
        }
        if (response.Status == 404 && uri == Quota)
        {
            return (null, "the account behind this token has no Copilot subscription (404); no Copilot session was started");
        }
        if (response.Status is < 200 or >= 300)
        {
            return (null, $"could not check the account: GitHub answered {response.Status}; no Copilot session was started");
        }
        try { return (JsonDocument.Parse(response.Body), null); }
        catch (JsonException) { return (null, "could not check the account: GitHub's answer could not be read; no Copilot session was started"); }
    }
}
