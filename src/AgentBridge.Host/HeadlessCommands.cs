using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Convert to headless (inbox-contract §7.6) from the person's own terminal: session.to-headless on this machine's host, as the app's row
// menu sends it. Refused inside an agent session, as the pipe refuses it to agents.
public static class HeadlessCommands
{
    public const string Usage = "agent-bridge-host fleet headless <session> [--profile <name>]";

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, Func<bool> refused, TextWriter output, TextWriter error) =>
        RunAsync(args, root, refused, output, error, async endpoint => await LocalClient.ConnectAsync(endpoint));

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, Func<bool> refused, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<IClientChannel>> connect)
    {
        int Invalid() { error.WriteLine("usage: " + Usage); return 2; }
        if (args.Count is not (3 or 5) || args[0] != "fleet" || args[1] != "headless" || args[2] is not { Length: > 0 and <= 256 } session
            || session.StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(session)) { return Invalid(); }
        var profile = args.Count == 5 && args[3] == "--profile" ? args[4] : args.Count == 3 ? "default" : null;
        if (profile is null || !Identity.IsValidProfile(profile)) { return Invalid(); }
        if (refused()) { error.WriteLine("agent-bridge-host: refused: converting a session to headless is for a person in their own terminal"); return 4; }
        try
        {
            await using var channel = await connect(LocalEndpoint.For(Path.Combine(root, profile)));
            await channel.HelloAsync();
            // The host waits up to 30 s for the console to exit and then for the keeper to load the session; a client deadline must not
            // abandon a conversion the host is still carrying out.
            var result = await channel.ReadAsync<ToHeadlessResult>(SessionHeadless.Op, new ToHeadlessRequest(session), timeout: Timeout.InfiniteTimeSpan);
            output.WriteLine(JsonSerializer.Serialize(result, ProtocolJson.Options));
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
