using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class AgentCommands
{
    public const string Usage = "agent-bridge-host agents adopt <session> [--scope read|read+reply] | agents revoke <session> | agents credential | agents lite kill [--profile <name>]";

    public static Task<int> RunWithProfileAsync(IReadOnlyList<string> args, string root, Func<bool> refused, TextWriter output, TextWriter error)
    {
        var rest = args.ToList();
        var p = rest.IndexOf("--profile");
        var profile = p < 0 ? "default" : rest.ElementAtOrDefault(p + 1);
        if (profile is null || !Identity.IsValidProfile(profile) || (p >= 0 && rest.LastIndexOf("--profile") != p))
        { error.WriteLine("agent-bridge-host: --profile requires one valid profile name"); return Task.FromResult(2); }
        if (p >= 0) { rest.RemoveRange(p, 2); }
        return RunAsync(rest, Path.Combine(root, profile), refused, output, error);
    }

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string folder, Func<bool> refused, TextWriter output, TextWriter error)
    {
        var verb = args.ElementAtOrDefault(1);
        var target = args.ElementAtOrDefault(2);
        var valid = args switch
        {
            ["agents", "credential"] => true,
            ["agents", "lite", "kill"] => true,
            ["agents", "revoke" or "adopt", var session] => !string.IsNullOrWhiteSpace(session) && !session.StartsWith("--", StringComparison.Ordinal),
            ["agents", "adopt", var session, "--scope", var scope] => !string.IsNullOrWhiteSpace(session)
                && !session.StartsWith("--", StringComparison.Ordinal) && AgentProtocol.AdoptableScopes.Contains(scope, StringComparer.Ordinal),
            _ => false,
        };
        if (!valid) { error.WriteLine("usage: " + Usage); return 2; }
        if (verb != "credential" && refused()) { return 4; }
        if (verb == "lite")
        {
            // L6: no pipe needed. The running host reads the epoch file afresh, stops its sends and tells the other hosts.
            var epoch = new Lite.LiteKill(folder, error.WriteLine).Kill();
            // The running host pushes only the saved epoch, so an unsaved one would tell no other machine.
            if (Lite.LiteKill.RecordedEpoch(folder) < epoch)
            {
                var here = Lite.LiteKill.IsOn(folder) ? "messaging is still on here; set agentMessaging.remote off" : "this machine is off";
                error.WriteLine($"agent-bridge-host: kill epoch {epoch} could not be saved, so no other machine will be told; {here}, then fix the folder and run the kill again");
                return 1;
            }
            // The running host stays off only through the setting, so a failed write is a failed kill here.
            if (Lite.LiteKill.IsOn(folder)) { error.WriteLine($"agent-bridge-host: kill epoch {epoch} saved, but agentMessaging.remote is still on; set it off"); return 1; }
            output.WriteLine($"own-agents messaging killed on this machine (epoch {epoch}); turning it on again takes config set agentMessaging.remote own-account here.");
            return 0;
        }
        if (!OperatingSystem.IsWindows()) { error.WriteLine("agent-bridge-host: adopting a session is Windows only for now"); return 2; }
        try
        {
            await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(folder));
            await channel.HelloAsync();
            if (verb == "credential")
            {
                var issued = await channel.CallAsync<AgentCredentialResult>(AgentProtocol.Credential);
                output.WriteLine(issued.Token);
                error.WriteLine($"credential for {issued.Principal}, scope {issued.Scope}, until {issued.ExpiresAt.ToLocalTime():g}. Keep it to this session.");
            }
            else if (verb == "adopt")
            {
                var adopted = await channel.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt,
                    new AgentAdoptRequest { Session = target!, Scope = args.Count == 5 ? args[4] : null });
                output.WriteLine($"adopted session {adopted.Session} as {adopted.Scope}; run agent-bridge-host agents credential --profile {Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))} inside it within {AgentProtocol.AdoptionMinutes} minutes.");
            }
            else
            {
                var revoked = await channel.CallAsync<AgentRevokeResult>(AgentProtocol.Revoke, new AgentRevokeRequest { Session = target! });
                output.WriteLine(revoked.Revoked ? $"session {revoked.Session} no longer acts as an agent" : $"session {revoked.Session} had no adoption or credential");
            }
            return 0;
        }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException)
        {
            error.WriteLine($"agent-bridge-host: {e.Message}");
            return 1;
        }
    }
}
