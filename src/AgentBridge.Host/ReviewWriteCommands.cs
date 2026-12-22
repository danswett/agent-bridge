using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// agent-bridge-host review claim|release|verdict (review-records.md S2c): this reader session's own record at one exact head,
// through the local host, as this session (AGENT_BRIDGE_TOKEN). The family is the host's (its launch of this session), never named
// here. A verdict's findings summary is read from a file (UTF-8, at most 4 KB). Prints the host's answer as one JSON line: the
// family and the caller's record, or only an error code; exits 1 on an error.
public static class ReviewWriteCommands
{
    public const string Usage = "agent-bridge-host review claim|release|verdict --repo <owner/name> --pr <n> --head <40-hex sha> [--verdict CLEAN|\"NOT CLEAN\"] [--summary-file <path>] [--profile <name>]";

    public static bool Handles(IReadOnlyList<string> args) => args.ElementAtOrDefault(0) == "review" && args.ElementAtOrDefault(1) is "claim" or "release" or "verdict";

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null) =>
        RunAsync(args, root, output, error, connect, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"));

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect, string? token)
    {
        if (Parse(args) is not { } o) { error.WriteLine("usage: " + Usage); return 2; }
        if (string.IsNullOrWhiteSpace(token)) { error.WriteLine($"review {o.Verb}: refused: no session credential in AGENT_BRIDGE_TOKEN"); return 1; }
        string? summary = null;
        if (o.SummaryFile is { } file)
        {
            try
            {
                // At most one byte past the limit (after a UTF-8 byte order mark) is read, so an oversized file is refused without
                // loading it.
                var bytes = new byte[Bom.Length + Fleet.ReviewRecordWriter.MaxSummary + 1];
                int length;
                await using (var stream = File.OpenRead(file)) { length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false); }
                if (Summary(bytes.AsSpan(0, length)) is not { } text) { error.WriteLine($"review verdict: the summary is over {Fleet.ReviewRecordWriter.MaxSummary} bytes"); return 2; }
                summary = text;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
            { error.WriteLine($"review verdict: the summary file could not be read ({e.GetType().Name})"); return 1; }
        }
        try
        {
            await using var channel = await (connect ?? (e => LocalClient.ConnectAsync(e)))(LocalEndpoint.For(Path.Combine(root, o.Profile)));
            await channel.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            object request = o.Verb != "verdict" ? new { repository = o.Repo, pr = o.Pr, head = o.Head }
                : summary is null ? new { repository = o.Repo, pr = o.Pr, head = o.Head, verdict = o.Verdict }
                : new { repository = o.Repo, pr = o.Pr, head = o.Head, verdict = o.Verdict, summary };
            var reply = await channel.CallAsync("review." + o.Verb, request);
            output.WriteLine(JsonSerializer.Serialize(reply, ProtocolJson.Options));
            return reply.TryGetProperty("error", out _) || !reply.TryGetProperty("record", out _) ? 1 : 0;
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e))
        {
            error.WriteLine($"review {o.Verb}: {e.Message}");
            return 1;
        }
    }

    static ReadOnlySpan<byte> Bom => [0xEF, 0xBB, 0xBF];

    // A summary file's text: strict UTF-8 without a leading byte order mark (an editor's, never part of the findings), or null when
    // what is left is over the limit.
    internal static string? Summary(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Bom)) { bytes = bytes[Bom.Length..]; }
        return bytes.Length > Fleet.ReviewRecordWriter.MaxSummary ? null : new UTF8Encoding(false, true).GetString(bytes);
    }

    internal sealed record Options(string Verb, string Repo, int Pr, string Head, string? Verdict, string? SummaryFile, string Profile);

    internal static Options? Parse(IReadOnlyList<string> args)
    {
        if (!Handles(args)) { return null; }
        var verb = args[1];
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Count; i += 2)
        {
            if (args[i] is not ("--repo" or "--pr" or "--head" or "--verdict" or "--summary-file" or "--profile") || i + 1 >= args.Count
                || !values.TryAdd(args[i], args[i + 1])) { return null; }
        }
        var profile = values.GetValueOrDefault("--profile") ?? "default";
        var verdict = values.GetValueOrDefault("--verdict");
        var summaryFile = values.GetValueOrDefault("--summary-file");
        if (values.GetValueOrDefault("--repo") is not { } repo || values.GetValueOrDefault("--head") is not { } head
            || !int.TryParse(values.GetValueOrDefault("--pr"), NumberStyles.None, CultureInfo.InvariantCulture, out var pr) || pr < 1
            || !Identity.IsValidProfile(profile)
            || (verb == "verdict" ? verdict is not ("CLEAN" or "NOT CLEAN") : verdict is not null || summaryFile is not null)) { return null; }
        return new(verb, repo, pr, head, verdict, summaryFile, profile);
    }
}
