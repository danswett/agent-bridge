using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Transport;

namespace AgentBridge.Quality;

static class ReplyConfirmDelays
{
    internal const string Usage = "  reply-confirm-delays [--path FILE ...] [--as-json]\n      Read host.log and host.log.1 in every profile by default; report reply recording delays.";
    const string Explanation = "NeverRecorded counts only replies whose 300 s late watch is known to be over; PendingOrNotObservable are replies still watched, or not observable (transcript unreadable, or the host stopped or started within the watch), so they are in neither NeverRecorded nor the delays.";
    static readonly Regex Confirm = new(@"reply (?<id>[0-9a-f]{8}) to \S+ confirm: (?<agent>\w+), (?<state>idle|working), typed (?<typed>\d+|\?), recorded (?<recorded>~?\d+|never), timeout (?<timeout>\d+) s, (?<outcome>\w+)$");
    static readonly Regex Late = new(@"reply (?<id>[0-9a-f]{8}) late: (?:recorded (?<recorded>~?\d+)|not recorded within (?<watch>\d+) s more|(?<unreadable>its transcript could not be read.*))$");
    static readonly Regex Stamp = new(@"^(?<at>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) ");
    static readonly Regex HostMark = new(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d (?:stopped$|watching \d+ live session\(s\) as )");
    sealed record Reply(string Agent, string State, long? Typed, string Recorded, int Timeout, string Outcome, string File, DateTime? At);
    sealed record Row(string Agent, string State, int Replies, int Delivered, int Unconfirmed, int RecordedLate,
        int NeverRecorded, int PendingOrNotObservable, long? P50Ms, long? P90Ms, long? P99Ms, long? MaxMs, string TimeoutS);

    internal static string[] DefaultPaths(string root) => Directory.Exists(root)
        ? Directory.EnumerateDirectories(root).SelectMany(p => new[] { Path.Combine(p, "logs", "host.log.1"), Path.Combine(p, "logs", "host.log") }).Where(File.Exists).ToArray() : [];

    [QualityCommand("reply-confirm-delays", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        try { return Run(args.ToArray(), output); }
        catch (UnauthorizedAccessException e) { throw new IOException(e.Message, e); }
        catch (OverflowException e) { throw new FormatException(e.Message, e); }
    }

    internal static int Run(string[] args, TextWriter output)
    {
        var paths = new List<string>();
        var json = false;
        for (var i = 0; i < args.Length; i++)
            if (args[i] == "--as-json") json = true;
            else if (args[i] == "--path" && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) paths.Add(args[++i]);
            else throw new ArgumentException($"Unexpected argument '{args[i]}'.\n{Usage}");
        if (paths.Count == 0)
        {
            var root = ProfileFolders.DefaultRoot;
            paths.AddRange(DefaultPaths(root));
            if (paths.Count == 0) throw new IOException($"No host.log found under {root}; pass --path.");
        }
        var replies = new Dictionary<string, Reply>();
        var lates = new Dictionary<string, string>();
        var ends = new Dictionary<string, DateTime?>();
        var marks = new Dictionary<string, List<DateTime>>();
        foreach (var file in paths)
        {
            ends[file] = null;
            marks[file] = [];
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var stamp = Stamp.Match(line);
                DateTime? at = stamp.Success ? DateTime.ParseExact(stamp.Groups["at"].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null;
                if (at is not null && (ends[file] is null || at > ends[file])) ends[file] = at;
                if (at is not null && HostMark.IsMatch(line)) marks[file].Add(at.Value);
                var match = Confirm.Match(line);
                string Value(string key) => match.Groups[key].Value;
                if (match.Success)
                    replies[Value("id")] = new(Value("agent"), Value("state"), Value("typed") == "?" ? null : long.Parse(Value("typed"), CultureInfo.InvariantCulture),
                        Value("recorded"), int.Parse(Value("timeout"), CultureInfo.InvariantCulture), Value("outcome"), file, at);
                else if ((match = Late.Match(line)).Success)
                    lates[Value("id")] = match.Groups["recorded"].Success ? Value("recorded") : match.Groups["unreadable"].Success ? "unobservable" : "never";
            }
        }
        var rows = new List<Row>();
        foreach (var group in replies.GroupBy(r => $"{r.Value.Agent}, {r.Value.State}", StringComparer.CurrentCultureIgnoreCase).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            var delays = new List<long>();
            int late = 0, never = 0, pending = 0;
            foreach (var (id, reply) in group)
            {
                var recorded = reply.Recorded;
                var wasLate = false;
                if (recorded == "never")
                {
                    recorded = lates.GetValueOrDefault(id) ?? "pending";
                    if (recorded == "pending" && reply.At is { } at && ends[reply.File] >= at.AddSeconds(300)
                        && !marks[reply.File].Any(m => m >= at && m <= at.AddSeconds(300))) recorded = "never";
                    wasLate = recorded is not ("never" or "pending" or "unobservable");
                }
                if (recorded is "never" or "pending" or "unobservable")
                {
                    if (recorded == "never") never++; else pending++;
                }
                else if (reply.Typed is { } typed)
                {
                    delays.Add(long.Parse(recorded.TrimStart('~'), CultureInfo.InvariantCulture) - typed);
                    if (wasLate) late++;
                }
            }
            delays.Sort();
            long? Percentile(double p) => delays.Count == 0 ? null : delays[Math.Min(delays.Count - 1, (int)Math.Floor(p * delays.Count))];
            var first = group.First().Value;
            rows.Add(new(first.Agent, first.State, group.Count(), group.Count(r => r.Value.Outcome.Equals("delivered", StringComparison.OrdinalIgnoreCase)),
                group.Count(r => r.Value.Outcome.Equals("unconfirmed", StringComparison.OrdinalIgnoreCase)), late, never, pending,
                Percentile(.5), Percentile(.9), Percentile(.99), Percentile(1), string.Join("/", group.Select(r => r.Value.Timeout).Distinct().Order())));
        }
        if (json)
        {
            if (rows.Count > 0) output.WriteLine(JsonSerializer.Serialize(rows.Count == 1 ? (object)rows[0] : rows, new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            if (rows.Count > 0)
            {
                var cells = rows.Select(r => JsonSerializer.SerializeToElement(r).EnumerateObject().Select(p => p.Value.ToString()).ToArray()).ToArray();
                var names = JsonSerializer.SerializeToElement(rows[0]).EnumerateObject().Select(p => p.Name).ToArray();
                var widths = names.Select((n, i) => Math.Max(n.Length, cells.Max(c => c[i].Length))).ToArray();
                string Format(string[] values) => string.Join(" ", values.Select((v, i) => i is >= 2 and <= 11 ? v.PadLeft(widths[i]) : v.PadRight(widths[i]))).TrimEnd();
                output.WriteLine();
                output.WriteLine(Format(names));
                output.WriteLine(Format(names.Select(n => new string('-', n.Length)).ToArray()));
                foreach (var cell in cells) output.WriteLine(Format(cell));
                output.WriteLine();
            }
            output.WriteLine(Explanation);
        }
        return 0;
    }
}
