using System.Net.Http.Headers;
using System.Text.Json;
using AgentBridge.Host.Core.Usage;

namespace AgentBridge.Host.Core.DevBox;

// One answer from Dev Center: its status and body. Body carries the service's error envelope,
// whose code says why far better than the status line does.
public sealed record DevCenterResponse(int Status, string Body)
{
    public bool Ok => Status is >= 200 and < 300;
}

// Dev Center's developer API, faked in tests: nothing in the test suites reaches Dev Center, and
// no test can move a real Dev Box's schedule.
public interface IDevCenterHttp
{
    Task<DevCenterResponse> SendAsync(HttpMethod method, Uri uri, string token, CancellationToken cancellationToken = default);
}

public sealed class DevCenterHttp(TimeSpan timeout) : IDevCenterHttp, IDisposable
{
    readonly HttpClient http = new() { Timeout = timeout };

    public async Task<DevCenterResponse> SendAsync(HttpMethod method, Uri uri, string token, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // As Invoke-RestMethod sends a POST with no body: an empty one.
        if (method == HttpMethod.Post) { request.Content = new ByteArrayContent([]); }
        using var response = await http.SendAsync(request, cancellationToken);
        return new DevCenterResponse((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }

    public void Dispose() => http.Dispose();
}

// A Dev Center token for the signed-in user, faked in tests. Throws DevBoxException, saying what
// to do, when there is none.
public interface IDevCenterToken
{
    Task<string> GetAsync(DevBoxIdentity identity, CancellationToken cancellationToken = default);
    Task<string> GetAsync(DevBoxIdentity identity, Action<string> step, CancellationToken cancellationToken = default) =>
        GetAsync(identity, cancellationToken);
}

public sealed class DevBoxException(string message) : Exception(message);

// The Azure CLI's own login, as agent-ha-bridge's Get-BridgeDevBoxAccessToken takes it: the user
// is already signed in to it on a Dev Box, and the token must be the user's, since users/me is
// the only scope that can skip or delay their own Dev Box. az runs windowless (the runner's
// CreateNoWindow, through cmd.exe for az.cmd), and what it prints is the token: never logged.
public sealed class AzCliToken(ICommandRunner runner, Func<string?> findAz) : IDevCenterToken
{
    public const string Resource = "https://devcenter.azure.com";
    public const string OwnerCheckResource = "https://management.azure.com/";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);
    public const int SubscriptionCap = 5;

    public Task<string> GetAsync(DevBoxIdentity identity, CancellationToken cancellationToken = default) =>
        GetAsync(identity, _ => { }, cancellationToken);

    public async Task<string> GetAsync(DevBoxIdentity identity, Action<string> step, CancellationToken cancellationToken = default)
    {
        var az = findAz() ?? throw new DevBoxException("the Azure CLI (az) was not found; install it and run 'az login' as this user");
        if (string.IsNullOrWhiteSpace(identity.TenantId) || string.IsNullOrWhiteSpace(identity.UserObjectId))
        { throw new DevBoxException("the Dev Box identity does not name its tenant and owning user; no token was requested"); }
        var found = new List<string>();
        var mismatch = false;
        // One call by the owning tenant: the default account's token can come from another directory.
        var token = await Run(["account", "get-access-token", "--tenant", identity.TenantId,
            "--resource", Resource, "--query", "accessToken", "-o", "tsv"]);
        if (await Owned("tenant token", token, ["--tenant", identity.TenantId]) is { } owned) { return owned; }
        var accounts = await Run(["account", "list", "--all", "-o", "json"]);
        if (accounts.Length == 0) { throw Failure("account list failed"); }
        try
        {
            using var doc = JsonDocument.Parse(accounts);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) { throw new JsonException(); }
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var account in doc.RootElement.EnumerateArray())
            {
                if (!string.Equals(Text(account, "tenantId"), identity.TenantId, StringComparison.OrdinalIgnoreCase)
                    || (account.TryGetProperty("isDefault", out var isDefault) && isDefault.ValueKind == JsonValueKind.True)
                    || Text(account, "id") is not { Length: > 0 } subscription || !tried.Add(subscription)) { continue; }
                if (tried.Count > SubscriptionCap) { throw Failure($"subscription token search reached cap {SubscriptionCap}"); }
                // --tenant alone still uses the default account's username. A subscription selects
                // both account and tenant; az refuses --subscription together with --tenant.
                token = await Run(["account", "get-access-token", "--subscription", subscription,
                    "--resource", Resource, "--query", "accessToken", "-o", "tsv"]);
                if (await Owned("subscription token", token, ["--subscription", subscription]) is { } bySubscription) { return bySubscription; }
            }
        }
        catch (JsonException) { throw Failure("account list could not be read; no Dev Center call was made"); }
        throw Failure("no matching tenant or subscription token");

        DevBoxException Failure(string reason, bool login = true) => new($"{reason}; expected tenant={Id(identity.TenantId)} oid={Id(identity.UserObjectId)}; " +
            $"found {Found()}. A different user's or directory's oid cannot match the owner" +
            (mismatch ? "; the signed-in oid can never match the owner, so no token was sent" : "") +
            (login ? ". Run 'az login' as this user in the owning tenant." : ". This is not a login problem: 'az login' will not fix it; this host must be updated to read it."));

        // Ids, exit codes and classes only: never token bytes or az's own text.
        string Found() => found.Count == 0 ? "no Azure CLI answer yet" : string.Join("; ", found);

        // The owner's Dev Center token, or null. az 2.94 can print an encrypted token (JWE: five parts) whose claims only Dev
        // Center reads (#6836). A Resource Manager token for the same --tenant or --subscription then names the account, read
        // before and after a fresh Dev Center token, so one account switch between calls fails; users/me binds the rest.
        async Task<string?> Owned(string stage, string candidate, string[] selection)
        {
            if (candidate.Split('.').Length != 5) { return Proves(stage, candidate) ? candidate : null; }
            string[] check = ["account", "get-access-token", .. selection, "--resource", OwnerCheckResource, "--query", "accessToken", "-o", "tsv"];
            if (!Proves(stage + " owner check", await Run(check))) { return null; }
            var fresh = await Run(["account", "get-access-token", .. selection, "--resource", Resource, "--query", "accessToken", "-o", "tsv"]);
            if (fresh.Split('.').Length != 5) { return Proves(stage, fresh) ? fresh : null; }
            return Proves(stage + " owner check", await Run(check)) ? fresh : null;
        }

        bool Proves(string stage, string candidate)
        {
            if (candidate.Length == 0) { return false; }
            if (Owns(candidate, identity, out var tenant, out var user)) { return true; }
            // Output this host cannot read is no account's: another subscription prints the same shape, so stop and say so.
            if (tenant is null && user is null)
            {
                found.Add($"{stage} exit=0 class=parse-error");
                throw Failure($"Azure CLI {stage} printed a token this host cannot read", login: false);
            }
            mismatch = true;
            found.Add($"{stage} exit=0 class=tenant-mismatch tenant={Id(tenant)} oid={Id(user)}");
            return false;
        }

        async Task<string> Run(IReadOnlyList<string> args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stage = (args[1] == "list" ? "account list" : args.Contains("--subscription") ? "subscription token" : "tenant token") + (args.Contains(OwnerCheckResource) ? " owner check" : "");
            step($"Azure CLI {stage}; expected tenant={Id(identity.TenantId)} oid={Id(identity.UserObjectId)}; found {Found()}");
            var result = await runner.RunAsync(az, args, Timeout, cancellationToken).WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!result.Ran) { found.Add($"{stage} class=not-started"); throw Failure($"Azure CLI {stage} could not be started"); }
            if (result.TimedOut) { found.Add($"{stage} class=timeout"); throw Failure($"Azure CLI {stage} did not answer within {Timeout.TotalSeconds:F0} s"); }
            // The runner keeps stdout only, so a failed call is classed by its exit code.
            if (result.ExitCode != 0) { found.Add($"{stage} exit={result.ExitCode} class=az-error"); return ""; }
            var output = result.Output.Trim();
            if (output.Length == 0) { found.Add($"{stage} exit=0 class=no-token"); }
            return output;
        }
    }

    static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    // Routing check only, not signature validation: Dev Center authenticates the token. Never
    // send a token for another signed-in user, and never include token bytes in an error.
    static string Id(string? value) => Guid.TryParse(value, out var id) ? id.ToString() : "unavailable";

    static bool Owns(string token, DevBoxIdentity identity, out string? tenant, out string? user)
    {
        tenant = user = null;
        var parts = token.Split('.');
        if (parts.Length != 3) { return false; }
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '=')));
            tenant = Text(claims.RootElement, "tid");
            user = Text(claims.RootElement, "oid");
            return string.Equals(tenant, identity.TenantId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(user, identity.UserObjectId, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is FormatException or JsonException) { return false; }
    }

    // az on PATH (this process's, then the user's and the machine's, read afresh: a host started
    // at logon can have a PATH from before the CLI was installed), else where its installer puts
    // it. On Windows it is az.cmd, which only runs through cmd.exe.
    public static string? Find()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "az.cmd", "az.exe", "az.bat" } : ["az"];
        var sources = new List<string?> { Environment.GetEnvironmentVariable("PATH") };
        if (OperatingSystem.IsWindows())
        {
            sources.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
            sources.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        }
        foreach (var source in sources)
        {
            foreach (var raw in (source ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dir = Environment.ExpandEnvironmentVariables(raw.Trim('"'));
                // A relative entry would search wherever the host was started from.
                if (!Path.IsPathFullyQualified(dir)) { continue; }
                foreach (var name in names)
                {
                    try
                    {
                        var candidate = Path.Combine(dir, name);
                        if (File.Exists(candidate)) { return candidate; }
                    }
                    catch (ArgumentException) { }
                }
            }
        }
        if (!OperatingSystem.IsWindows()) { return null; }
        return new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)") }
            .Where(d => !string.IsNullOrEmpty(d))
            .Select(d => Path.Combine(d!, "Microsoft SDKs", "Azure", "CLI2", "wbin", "az.cmd"))
            .FirstOrDefault(File.Exists);
    }
}
