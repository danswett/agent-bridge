using System.Globalization;
using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class SendsCommands
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    sealed record SendRecord(DateTimeOffset At, string? Direction, string? Request, string Principal, string? Target, string Outcome);
    sealed record SendPair(string Principal, string? Target, Dictionary<string, int> Counts, DateTimeOffset First, DateTimeOffset Last);
    sealed record SendHour(DateTimeOffset Hour, Dictionary<string, int> Counts);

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
        var counts = Count(records);
        // Per sender-receiver pair, as the retired Get-SendLog* scripts reported (#5413). A terminal
        // row repeats its attempt's principal and target, so both land in the same pair.
        var pairs = records.GroupBy(r => (r.Principal, r.Target))
            .OrderBy(g => g.Key.Principal, StringComparer.Ordinal).ThenBy(g => g.Key.Target, StringComparer.Ordinal)
            .Select(g => new SendPair(g.Key.Principal, g.Key.Target, Count(g), g.Min(r => r.At), g.Max(r => r.At))).ToList();
        // The retired hourly report (#5413). Records are already in Pacific, so the hour start keeps
        // its offset: the fall-back hour that happens twice stays two buckets, not one.
        var hours = records.GroupBy(r => new DateTimeOffset(r.At.Year, r.At.Month, r.At.Day, r.At.Hour, 0, 0, r.At.Offset))
            .OrderBy(g => g.Key).Select(g => new SendHour(g.Key, Count(g))).ToList();
        if (json) { output.WriteLine(JsonSerializer.Serialize(new { complete, counts, pairs, hours, records }, Json)); }
        else
        {
            output.WriteLine(FormattableString.Invariant($"sends list: {records.Count} audit records ({(complete ? "complete" : "incomplete")})"));
            foreach (var (outcome, count) in counts)
            { output.WriteLine($"{JsonSerializer.Serialize(outcome, Json)}: {count.ToString(CultureInfo.InvariantCulture)}"); }
            output.WriteLine(FormattableString.Invariant($"{pairs.Count} sender-receiver pairs"));
            foreach (var pair in pairs) { output.WriteLine("pair " + JsonSerializer.Serialize(pair, Json)); }
            output.WriteLine(FormattableString.Invariant($"{hours.Count} hours"));
            foreach (var hour in hours) { output.WriteLine("hour " + JsonSerializer.Serialize(hour, Json)); }
            foreach (var record in records) { output.WriteLine(JsonSerializer.Serialize(record, Json)); }
        }
        return complete ? 0 : 1;
    }

    static Dictionary<string, int> Count(IEnumerable<SendRecord> rows) =>
        rows.GroupBy(r => r.Outcome).OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
}
