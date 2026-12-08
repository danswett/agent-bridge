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
}

public sealed class DevBoxException(string message) : Exception(message);

// The Azure CLI's own login, as agent-ha-bridge's Get-BridgeDevBoxAccessToken takes it: the user
// is already signed in to it on a Dev Box, and the token must be the user's, since users/me is
// the only scope that can skip or delay their own Dev Box. az runs windowless (the runner's
// CreateNoWindow, through cmd.exe for az.cmd), and what it prints is the token: never logged.
public sealed class AzCliToken(ICommandRunner runner, Func<string?> findAz) : IDevCenterToken
{
    public const string Resource = "https://devcenter.azure.com";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    public async Task<string> GetAsync(DevBoxIdentity identity, CancellationToken cancellationToken = default)
    {
        var az = findAz() ?? throw new DevBoxException("the Azure CLI (az) was not found; install it and run 'az login' as this user");
        if (string.IsNullOrWhiteSpace(identity.TenantId) || string.IsNullOrWhiteSpace(identity.UserObjectId))
        { throw new DevBoxException("the Dev Box identity does not name its tenant and owning user; no token was requested"); }
        var accounts = await Run(["account", "list", "--all", "-o", "json"]);
        if (accounts.Length == 0) { throw new DevBoxException("No Dev Center token. Run 'az login' as this user."); }
        try
        {
            using var doc = JsonDocument.Parse(accounts);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) { throw new JsonException(); }
            foreach (var account in doc.RootElement.EnumerateArray())
            {
                if (!string.Equals(Text(account, "tenantId"), identity.TenantId, StringComparison.OrdinalIgnoreCase)
                    || Text(account, "id") is not { Length: > 0 } subscription) { continue; }
                // --tenant alone still uses the default account's username. Select a cached
                // subscription explicitly, without changing az's default, then check its owner.
                var token = await Run(["account", "get-access-token", "--subscription", subscription, "--tenant", identity.TenantId,
                    "--resource", Resource, "--query", "accessToken", "-o", "tsv"]);
                if (Owns(token, identity)) { return token; }
            }
        }
        catch (JsonException) { throw new DevBoxException("the Azure CLI account list could not be read; no Dev Center call was made"); }
        throw new DevBoxException("No Dev Center token for this Dev Box's tenant and owning user. Run 'az login' as this user.");

        async Task<string> Run(IReadOnlyList<string> args)
        {
            var result = await runner.RunAsync(az, args, Timeout, cancellationToken);
            if (!result.Ran) { throw new DevBoxException($"the Azure CLI ({az}) could not be started"); }
            if (result.TimedOut) { throw new DevBoxException($"the Azure CLI did not answer within {Timeout.TotalSeconds:F0} s"); }
            return result.ExitCode == 0 ? result.Output.Trim() : "";
        }
    }

    static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    // Routing check only, not signature validation: Dev Center authenticates the token. Never
    // send a token for another signed-in user, and never include token bytes in an error.
    static bool Owns(string token, DevBoxIdentity identity)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) { return false; }
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '=')));
            return string.Equals(Text(claims.RootElement, "tid"), identity.TenantId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Text(claims.RootElement, "oid"), identity.UserObjectId, StringComparison.OrdinalIgnoreCase);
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
