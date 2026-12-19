using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Convert to headless (inbox-contract §7.6) from a terminal: session.to-headless on this machine's host, as the app's Details action sends
// it. Inside an agent session it carries that session's own credential (AGENT_BRIDGE_TOKEN), as fleet end does; with none it is refused.
// --target (an agent only): another host of the account, by device id or node id, which converts and audits it.
public static class HeadlessCommands
{
    public const string Usage = "agent-bridge-host fleet headless <session> [--target <machine>] [--profile <name>]";

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, string? token, Func<bool> refused, TextWriter output, TextWriter error) =>
        RunAsync(args, root, token, refused, output, error, async endpoint => await LocalClient.ConnectAsync(endpoint));

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, string? token, Func<bool> refused, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<IClientChannel>> connect)
    {
        var agent = !string.IsNullOrWhiteSpace(token);
        int Invalid() { error.WriteLine("usage: " + Usage); return 2; }
        if (args.Count is not (3 or 5 or 7) || args[0] != "fleet" || args[1] != "headless" || args[2] is not { Length: > 0 and <= 256 } session
            || session.StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(session)) { return Invalid(); }
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 3; i < args.Count; i += 2)
        {
            if (args[i] is not ("--target" or "--profile") || !flags.TryAdd(args[i], args[i + 1])) { return Invalid(); }
        }
        var profile = flags.GetValueOrDefault("--profile", "default");
        var target = flags.GetValueOrDefault("--target");
        if (!Identity.IsValidProfile(profile) || target is not null && (target.Length is 0 or > 64 || target.StartsWith("--", StringComparison.Ordinal))) { return Invalid(); }
        if (!agent && refused()) { error.WriteLine("agent-bridge-host: refused: inside an agent session, converting needs its credential in AGENT_BRIDGE_TOKEN"); return 4; }
        try
        {
            await using var channel = await connect(LocalEndpoint.For(Path.Combine(root, profile)));
            await channel.HelloAsync();
            if (agent) { await channel.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = token }); }
            // The host waits up to 30 s for the console to exit and then for the keeper to load the session; a client deadline must not
            // abandon a conversion the host is still carrying out.
            var result = await channel.ReadAsync<ToHeadlessResult>(SessionHeadless.Op, new ToHeadlessRequest(session, target), timeout: Timeout.InfiniteTimeSpan);
            output.WriteLine(JsonSerializer.Serialize(result, ProtocolJson.Options));
            // unconfirmed: the other host's answer was lost, so the session may have been converted.
            if (result is { Outcome: ToHeadlessOutcome.Refused, Reason: "unconfirmed" })
            { error.WriteLine("agent-bridge-host: conversion result unavailable; check the session on that machine before trying again"); return 1; }
            return result.Outcome == ToHeadlessOutcome.Converted ? 0 : 4;
        }
        catch (Exception e) when (e is HostErrorException or LocalRefusedException)
        {
            error.WriteLine("agent-bridge-host: refused: the host refused this conversion");
            return 4;
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException)
        {
            error.WriteLine("agent-bridge-host: conversion result unavailable; check the session at this machine before trying again");
            return 1;
        }
    }
}
