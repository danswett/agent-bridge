using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Usage;

namespace AgentBridge.Host.Delivery;

// The check behind ILaunchAccount: reads COPILOT_GITHUB_TOKEN from the user-level environment
// (the host's own process environment may predate it: Windows Terminal tabs started weeks ago
// have none), then asks GitHub with that same token who it is and whether it has quota. The
// decision is on the data returned; the only clock is the HTTP client's own last-resort timeout,
// reported as a fault, never as an answer (#1511). The token is never logged or put in a reason:
// only its length and the account's login are. signedIn is the account the Copilot CLI last signed in as
// (config.json lastLoggedInUser), and stored that sign-in's own token (CopilotCredentials.StoredToken), read only
// for a github.com sign-in, so the launch.copilotAccount pin names one account, never a GHE namesake. That token is
// checked like the PAT and handed to the child as the same variable, so GH_TOKEN or gh never picks the account.
public sealed class CopilotLaunchAccount(IUsageHttp http, Func<string?>? readToken = null, Action<string>? log = null,
    Func<(string Login, string? Host)?>? signedIn = null, Func<string, string?>? stored = null, string? machine = null) : ILaunchAccount
{
    public const string Variable = "COPILOT_GITHUB_TOKEN";

    static readonly Uri Who = new("https://api.github.com/user");
    static readonly Uri Quota = new("https://api.github.com/copilot_internal/user");

    readonly string host = string.IsNullOrWhiteSpace(machine) ? Environment.MachineName : machine;

    readonly Func<string?> read = readToken ?? UserToken;
    readonly Action<string> say = log ?? (_ => { });
    readonly Func<(string Login, string? Host)?> cli = signedIn ?? (() => null);
    readonly Func<string, string?> storedToken = stored ?? (_ => null);

    // The user-level value on Windows, where it is stored; elsewhere the environment is all there is.
    public static string? UserToken() =>
        OperatingSystem.IsWindows()
            ? Environment.GetEnvironmentVariable(Variable, EnvironmentVariableTarget.User)
            : Environment.GetEnvironmentVariable(Variable);

    public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken) => CheckAsync(expectedLogin, CopilotAuth.Pat, cancellationToken);

    public Task<LaunchAccount> CheckAsync(string? expectedLogin, CopilotAuth auth, CancellationToken cancellationToken)
    {
        var token = auth == CopilotAuth.Cli ? null : read()?.Trim();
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
            return Verify(token, Variable, auth, expectedLogin, cancellationToken);
        }
        var signed = cli();
        var login = signed?.Login.Trim();
        var fix = expectedLogin is { Length: > 0 } ? $"run copilot and /login as {Shown(expectedLogin)}" : "run copilot and /login";
        if (string.IsNullOrEmpty(login))
        {
            return Task.FromResult(LaunchAccount.Refuse(auth == CopilotAuth.Cli
                ? $"the Copilot CLI is not signed in on this machine (its config.json names no lastLoggedInUser), so no Copilot session was started; {fix}"
                : $"there is no Copilot account to launch with: {Variable} is not set and the Copilot CLI is not signed in, so no Copilot session was started; {fix}, or set {Variable} to a token"));
        }
        if (!string.Equals(signed!.Value.Host?.Trim().TrimEnd('/'), "https://github.com", StringComparison.OrdinalIgnoreCase))
        {
            var where = signed.Value.Host is { Length: > 0 } h ? $"on {ShownHost(h)}" : "on a host its config.json does not name";
            return Task.FromResult(LaunchAccount.Refuse($"the Copilot CLI is signed in as {Shown(login)} {where}, not github.com, so no Copilot session was started; {fix} on github.com"));
        }
        if (expectedLogin is { Length: > 0 } && !string.Equals(login, expectedLogin, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(LaunchAccount.Refuse($"the Copilot CLI is signed in as {Shown(login)}, not the account this host is set to launch with ({Shown(expectedLogin)}); no Copilot session was started; {fix}"));
        }
        if (storedToken(login!)?.Trim() is not { } signedInToken || !CopilotCredentials.LooksLikeToken(signedInToken))
        {
            return Task.FromResult(LaunchAccount.Refuse($"the Copilot CLI is signed in as {Shown(login)}, but its stored sign-in cannot be read here, so no Copilot session was started; {fix}"));
        }
        // Its owner must be the login it is stored under, which the pin already matched.
        return Verify(signedInToken, "the Copilot CLI's sign-in", auth, login, cancellationToken);
    }

    // A named token (launch.tokens) read from the credential store at launch; reasons and logs name it, never its value.
    // It is spent as a token, never swapped for the Copilot CLI's sign-in.
    public Task<LaunchAccount> CheckTokenAsync(string name, string token, string? expectedLogin, CancellationToken cancellationToken)
    {
        token = token.Trim();
        return CopilotCredentials.LooksLikeToken(token) ? Verify(token, $"token '{Launch.AgentToken.LogName(name)}'", CopilotAuth.Pat, expectedLogin, cancellationToken)
            : Task.FromResult(LaunchAccount.Refuse($"token '{Launch.AgentToken.LogName(name)}' in the credential store is not a token ({token.Length} characters), so no Copilot session was started"));
    }

    async Task<LaunchAccount> Verify(string token, string source, CopilotAuth auth, string? expectedLogin, CancellationToken cancellationToken)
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
        if (string.IsNullOrEmpty(login)) { return LaunchAccount.Refuse($"could not check {Subject(source)}: GitHub did not say whose token this is; no Copilot session was started"); }
        if (expectedLogin is { Length: > 0 } && !string.Equals(login, expectedLogin, StringComparison.OrdinalIgnoreCase))
        {
            return LaunchAccount.Refuse($"{source} belongs to {Shown(login)}, not the account this host is set to launch with ({Shown(expectedLogin)}); no Copilot session was started");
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
        say($"launch: Copilot account {Shown(login)} from {source} (launch.copilotAuth {auth.ToString().ToLowerInvariant()}, token {token.Length} characters){note}");
        return LaunchAccount.Allowed(token);
    }

    // #9088: a reason is returned to the sender and logged, so a configured or reported value goes in only when it has the shape
    // it claims; a token pasted into launch.copilotAccount is described by its length, never echoed, even when it is also
    // login-shaped (sk-..., or a 32+ mixed run): AgentToken.IsLogin applies the same secret-shape rejection as a token name.
    static string Shown(string? login) => login is { Length: > 0 } && LoginShape.IsMatch(login) && Launch.AgentToken.IsLogin(login) ? login : $"(not a GitHub login, {login?.Length ?? 0} characters)";
    static string ShownHost(string host) => HostShape.IsMatch(host.Trim()) ? host.Trim() : $"(not a host URL, {host.Length} characters)";
    static readonly Regex LoginShape = new("^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$", RegexOptions.CultureInvariant);
    static readonly Regex HostShape = new(@"^https?://[A-Za-z0-9.-]{1,253}(?::[0-9]{1,5})?/?$", RegexOptions.CultureInvariant);
    // null when GitHub reported no figure: unknown is not zero.
    static double? Remaining(JsonElement response, out bool unlimited)
    {
        unlimited = false;
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("quota_snapshots", out var snapshots) || snapshots.ValueKind != JsonValueKind.Object
            || !snapshots.TryGetProperty("premium_interactions", out var premium) || premium.ValueKind != JsonValueKind.Object) { return null; }
        unlimited = premium.TryGetProperty("unlimited", out var u) && u.ValueKind == JsonValueKind.True;
        return premium.TryGetProperty("remaining", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;
    }

    // A named token is named, so its owner can tell which one failed; the environment variable and the sign-in keep the plain wording.
    static string Subject(string source) => source.StartsWith("token '", StringComparison.Ordinal) ? $"the account for {source}" : "the account";

    async Task<(JsonDocument? Body, string? Problem)> Get(Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers, string source, CancellationToken cancellationToken)
    {
        UsageHttpResponse response;
        try { response = await http.GetAsync(uri, headers, cancellationToken); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            // Never the exception's text: a client's message can name what was sent.
            return (null, $"could not check {Subject(source)}: {(e is TaskCanceledException ? "the request to GitHub timed out" : "GitHub could not be reached")}; no Copilot session was started");
        }
        if (response.Status is 401 or 403)
        {
            // #9088: name the credential, the host and GitHub's answer, so the sender knows what to fix.
            return (null, $"{source} on {host} was rejected by GitHub ({response.Status}): it is expired or revoked, or the account has no Copilot access; no Copilot session was started");
        }
        if (response.Status == 404 && uri == Quota)
        {
            return (null, "the account behind this token has no Copilot subscription (404); no Copilot session was started");
        }
        if (response.Status is < 200 or >= 300)
        {
            return (null, $"could not check {Subject(source)}: GitHub answered {response.Status}; no Copilot session was started");
        }
        try { return (JsonDocument.Parse(response.Body), null); }
        catch (JsonException) { return (null, $"could not check {Subject(source)}: GitHub's answer could not be read; no Copilot session was started"); }
    }
}
