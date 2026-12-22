using System.Globalization;
using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// agent-bridge-host review read (review-records.md S1b): this session's relay review-read for one pull request's exact head,
// through the local host, as this session (AGENT_BRIDGE_TOKEN). Prints the host's answer as one JSON line: head,
// at and records, or only an error code. CI's review-need --source relay is its first caller.
public static class ReviewReadCommands
{
    public const string Usage = "agent-bridge-host review read --repo <owner/name> --pr <n> --head <40-hex sha> [--profile <name>]";

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null) =>
        RunAsync(args, root, output, error, connect, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"));

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect, string? token)
    {
        if (Parse(args) is not { } o) { error.WriteLine("usage: " + Usage); return 2; }
        if (string.IsNullOrWhiteSpace(token)) { error.WriteLine("review read: refused: no session credential in AGENT_BRIDGE_TOKEN"); return 1; }
        try
        {
            await using var channel = await (connect ?? (e => LocalClient.ConnectAsync(e)))(LocalEndpoint.For(Path.Combine(root, o.Profile)));
            await channel.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            // The host waits up to the relay's seat budget; outwait it so a late answer still reaches the caller.
            var reply = await channel.CallAsync(Fleet.ReviewRecordReader.Op, new { repository = o.Repo, pr = o.Pr, head = o.Head },
                RelayClient.SeatRequestBudget + TimeSpan.FromSeconds(15));
            output.WriteLine(JsonSerializer.Serialize(reply, ProtocolJson.Options));
            return reply.TryGetProperty("error", out _) || !reply.TryGetProperty("records", out _) ? 1 : 0;
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e))
        {
            error.WriteLine($"review read: {e.Message}");
            return 1;
        }
    }

    internal sealed record Options(string Repo, int Pr, string Head, string Profile);

    internal static Options? Parse(IReadOnlyList<string> args)
    {
        if (args.ElementAtOrDefault(0) != "review" || args.ElementAtOrDefault(1) != "read") { return null; }
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Count; i += 2)
        {
            if (args[i] is not ("--repo" or "--pr" or "--head" or "--profile") || i + 1 >= args.Count || !values.TryAdd(args[i], args[i + 1])) { return null; }
        }
        var profile = values.GetValueOrDefault("--profile") ?? "default";
        if (values.GetValueOrDefault("--repo") is not { } repo || values.GetValueOrDefault("--head") is not { } head
            || !int.TryParse(values.GetValueOrDefault("--pr"), NumberStyles.None, CultureInfo.InvariantCulture, out var pr) || pr < 1
            || !Fleet.ReviewRecordReader.RepoPattern().IsMatch(repo) || !Fleet.ReviewRecordReader.HeadPattern().IsMatch(head)
            || !Identity.IsValidProfile(profile)) { return null; }
        return new(repo, pr, head, profile);
    }
}
