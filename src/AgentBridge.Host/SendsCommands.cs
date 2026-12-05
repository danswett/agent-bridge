using System.Globalization;
using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class SendsCommands
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    sealed record SendRecord(DateTimeOffset At, string? Direction, string? Request, string Principal, string? Target, string Outcome);

    public static int Run(IReadOnlyList<string> args, string profileRoot, TextWriter output, TextWriter error)
    {
        int Invalid()
        {
            error.WriteLine("usage: agent-bridge-host sends list [--since <ISO time with offset>] [--json] [--profile <name>]");
            return 2;
        }
        if (args.Count < 2 || args[0] != "sends" || args[1] != "list") { return Invalid(); }
        var json = false;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--json" && !json) { json = true; continue; }
            if (args[i] is not ("--since" or "--profile") || i + 1 >= args.Count
                || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-')
                || !options.TryAdd(args[i], args[i + 1])) { return Invalid(); }
            i++;
        }
        if (!Identity.IsValidProfile(options.GetValueOrDefault("--profile", "default"))
            || options.TryGetValue("--since", out var since) && !AuditCommands.TryParseTime(since, out _)) { return Invalid(); }

        var readArgs = new List<string> { "audit", "--action", "agent.send" };
        foreach (var (key, value) in options) { readArgs.Add(key); readArgs.Add(value); }
        var records = new List<SendRecord>();
        using var diagnostics = new StringWriter(CultureInfo.InvariantCulture);
        var code = AuditCommands.Read(readArgs, profileRoot, TextWriter.Null, diagnostics, row =>
            records.Add(new SendRecord(TimeZoneInfo.ConvertTime(row.At, Pacific), row.Direction, row.Request,
                row.Principal, row.Target, row.Outcome)));
        error.Write(diagnostics.ToString());
        if (code != 0) { return code; }
        var complete = diagnostics.GetStringBuilder().Length == 0;
        var counts = records.GroupBy(r => r.Outcome).OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        if (json) { output.WriteLine(JsonSerializer.Serialize(new { complete, counts, records }, Json)); }
        else
        {
            output.WriteLine(FormattableString.Invariant($"sends list: {records.Count} audit records ({(complete ? "complete" : "incomplete")})"));
            foreach (var (outcome, count) in counts)
            { output.WriteLine($"{JsonSerializer.Serialize(outcome, Json)}: {count.ToString(CultureInfo.InvariantCulture)}"); }
            foreach (var record in records) { output.WriteLine(JsonSerializer.Serialize(record, Json)); }
        }
        return complete ? 0 : 1;
    }
}
