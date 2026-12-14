using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// Slice 1 of "review per PR head" (#7274's gap 1): for one pull request's exact head, which required reader families still
/// need a read. Pack-side and dark: it only reads durable verdict records and claims, and never launches, claims, posts,
/// judges or arms. A verdict counts only when its header binds it to this repository, pull request, exact 40-hex head and a
/// model of the family it is filed under; anything else is reported invalid for a person, never read as done or as needed.
/// The first record source is today's verdict folder (root and processed/ for verdicts, claims/ for reader claims, files named
/// repo-pr-head8-family); slice 1b adds the relay's durable review records (ReviewNeedRelay.cs), with the folder as the fallback.
/// </summary>
static partial class ReviewNeed
{
    internal const string Usage = """
          review-need --repo owner/name --pr N --head SHA [--verdicts DIR] [--source files|relay|auto] [--host PATH]
                      [--families gpt,sonnet] [--claim-minutes M] [--json]
              Which required reader families a PR's exact head still needs, from the verdict records in DIR
              (DIR and DIR/processed: repo-pr-head8-family.txt; DIR/claims: .claim; the default source, files), the
              relay's review records through this session's host (relay: agent-bridge-host review read), or both
              (auto: the relay's answer unless it is only needed, else DIR's; DIR alone if the relay cannot answer).
              Read-only: never launches, claims, posts or arms.

        """;

    internal enum State { Clean, NotClean, Claimed, Stale, Needed, Invalid }

    internal static readonly TimeSpan ClaimSkew = TimeSpan.FromMinutes(5);

    internal sealed record FamilyNeed(string Family, State State, string Key, string? Record, IReadOnlyList<string> OtherHeads, string? Why)
    {
        public bool Launch => State is State.Needed or State.Stale;
    }

    internal sealed record VerdictFile(string Path, string Text);
    internal sealed record ClaimFile(string Path, DateTimeOffset Written);

    /// <summary>The records one family of one pull request has, whatever their head.</summary>
    internal interface IRecords
    {
        IReadOnlyList<VerdictFile> Verdicts(string repoName, int pr, string family);
        IReadOnlyList<ClaimFile> Claims(string repoName, int pr, string head8, string family);
    }

    [QualityCommand("review-need", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, host => new HostRelay(host));

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<string, IRelay> relayAt)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name == "--json") { options["json"] = ""; continue; }
            if (name is not ("--repo" or "--pr" or "--head" or "--verdicts" or "--families" or "--claim-minutes" or "--source" or "--host"))
                throw new ArgumentException($"Unexpected argument '{name}'.");
            if (i + 1 == args.Count || !options.TryAdd(name[2..], args[++i]))
                throw new ArgumentException($"{name} needs one value.");
        }
        string Need(string key) => options.GetValueOrDefault(key) ?? throw new ArgumentException($"review-need needs --{key}.");
        var repo = Need("repo");
        var head = Need("head");
        var source = options.GetValueOrDefault("source") ?? "files";
        if (source is not ("files" or "relay" or "auto")) throw new ArgumentException("--source must be files, relay or auto.");
        if (source == "relay" && options.ContainsKey("verdicts")) throw new ArgumentException("--source relay reads no verdict folder; drop --verdicts or use --source auto.");
        var directory = source == "relay" ? null : Need("verdicts");
        if (!RepoPattern().IsMatch(repo)) throw new ArgumentException("--repo must be owner/name.");
        if (!int.TryParse(Need("pr"), NumberStyles.None, CultureInfo.InvariantCulture, out var pr) || pr <= 0) throw new ArgumentException("--pr must be a positive number.");
        if (!HeadPattern().IsMatch(head)) throw new ArgumentException("--head must be the full 40-character lowercase commit SHA.");
        var families = (options.GetValueOrDefault("families") ?? "gpt,sonnet").Split(',');
        if (families.Length == 0 || families.Any(f => !FamilyPattern().IsMatch(f)) || families.Distinct(StringComparer.Ordinal).Count() != families.Length)
            throw new ArgumentException("--families must be distinct lowercase names, comma-separated.");
        var claimMinutes = options.TryGetValue("claim-minutes", out var m)
            ? int.TryParse(m, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : throw new ArgumentException("--claim-minutes must be a positive number.")
            : 120;
        if (directory is not null && !Directory.Exists(directory)) throw new ArgumentException($"No verdict folder at {directory}.");

        var relay = source == "files" ? null : relayAt(options.GetValueOrDefault("host") ?? "agent-bridge-host").Read(repo, pr, head);
        if (source == "relay" && relay!.Error is { } refused) throw new InvalidOperationException($"review-need: the relay could not answer: {refused}");
        var files = directory is null ? null : Evaluate(repo, pr, head, families, new FolderRecords(directory), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(claimMinutes));
        var fromRelay = relay?.Records is { } records ? EvaluateRelay(repo, pr, head, families, records) : null;
        var needs = fromRelay is null ? [.. files!.Select(f => (Need: f, Source: "files"))] : files is null ? [.. fromRelay.Select(r => (Need: r, Source: "relay"))] : Combine(fromRelay, files);
        if (options.ContainsKey("json"))
        {
            output.WriteLine(JsonSerializer.Serialize(needs.Select(s => (n: s.Need, s.Source)).Select(x => new
            {
                family = x.n.Family, state = Name(x.n.State), key = x.n.Key, launch = x.n.Launch, record = x.n.Record, otherHeads = x.n.OtherHeads, why = x.n.Why, source = x.Source,
            })));
        }
        else
        {
            if (relay?.Error is { } unanswered) output.WriteLine($"relay: {unanswered}; the verdict folder alone was read");
            foreach (var n in needs.Select(s => s.Need))
                output.WriteLine($"{n.Key} {Name(n.State)}{(n.Record is null ? "" : $" {n.Record}")}{(n.OtherHeads.Count == 0 ? "" : $" (other heads: {string.Join(", ", n.OtherHeads)})")}{(n.Why is null ? "" : $": {n.Why}")}");
            var launch = string.Join(",", needs.Where(s => s.Need.Launch).Select(s => s.Need.Family));
            output.WriteLine($"launch: {(launch.Length > 0 ? launch : "none")}");
        }
        return 0;
    }

    internal static string Name(State state) => state switch
    {
        State.Clean => "clean",
        State.NotClean => "not-clean",
        State.Claimed => "claimed",
        State.Stale => "stale",
        State.Needed => "needed",
        _ => "invalid",
    };

    /// <summary>One answer per required family, in the order given.</summary>
    internal static IReadOnlyList<FamilyNeed> Evaluate(string repo, int pr, string head, IReadOnlyList<string> families, IRecords records,
        DateTimeOffset now, TimeSpan claimLife)
    {
        var name = repo.Split('/')[1];
        var head8 = head[..8];
        var result = new List<FamilyNeed>();
        foreach (var family in families)
        {
            var key = $"{repo}#{pr}@{head}/{family}";
            var current = new List<(VerdictFile File, bool Clean)>();
            var other = new SortedSet<string>(StringComparer.Ordinal);
            string? invalid = null;
            foreach (var file in records.Verdicts(name, pr, family))
            {
                var fileHead8 = FileHead8(Path.GetFileName(file.Path), name, pr, family);
                var (header, why) = ParseHeader(file.Text, name, pr, family);
                if (header is null || fileHead8 is null) { if (fileHead8 == head8) invalid ??= $"{file.Path}: {why ?? "unexpected file name"}"; continue; }
                if (!header.Value.Head.StartsWith(fileHead8, StringComparison.Ordinal))
                {
                    if (fileHead8 == head8) invalid ??= $"{file.Path}: its header names head {header.Value.Head}, not the file's {fileHead8}";
                    continue;
                }
                if (header.Value.Head == head) current.Add((file, header.Value.Clean));
                else if (fileHead8 == head8) invalid ??= $"{file.Path}: its header names head {header.Value.Head}, a different commit with the same first 8 characters";
                else other.Add(fileHead8);
            }
            if (invalid is not null) { result.Add(new(family, State.Invalid, key, null, [.. other], invalid)); continue; }
            if (current.Count > 0)
            {
                if (current.Select(c => c.Clean).Distinct().Count() > 1)
                {
                    result.Add(new(family, State.Invalid, key, null, [.. other], "records for this head disagree (CLEAN and NOT CLEAN)"));
                    continue;
                }
                var chosen = current.OrderBy(c => c.File.Path, StringComparer.Ordinal).First();
                result.Add(new(family, chosen.Clean ? State.Clean : State.NotClean, key, chosen.File.Path, [.. other], null));
                continue;
            }
            // Live: written within the claim's life, allowing 5 minutes of clock skew; one dated further ahead holds nothing.
            var live = records.Claims(name, pr, head8, family)
                .Where(c => now - c.Written >= -ClaimSkew && now - c.Written < claimLife).OrderBy(c => c.Path, StringComparer.Ordinal).FirstOrDefault();
            if (live is not null) { result.Add(new(family, State.Claimed, key, live.Path, [.. other], null)); continue; }
            result.Add(new(family, other.Count > 0 ? State.Stale : State.Needed, key, null, [.. other], null));
        }
        return result;
    }

    // A verdict's first line: VERDICT name#pr <40-hex head> <model> [FULL|PARTIAL] CLEAN|NOT CLEAN [more]. Any NOT CLEAN counts as not
    // clean; only a bare FULL CLEAN counts as clean. A PARTIAL or scoped (SCOPE=...) CLEAN is no whole read: invalid, for a person.
    internal static ((string Head, bool Clean)? Header, string? Why) ParseHeader(string text, string name, int pr, string family)
    {
        var first = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        var match = HeaderPattern().Match(first);
        if (!match.Success) return (null, "its first line is not 'VERDICT repo#pr head model FULL CLEAN|NOT CLEAN'");
        if (match.Groups["repo"].Value != name || match.Groups["pr"].Value != pr.ToString(CultureInfo.InvariantCulture))
            return (null, $"its header is for {match.Groups["repo"].Value}#{match.Groups["pr"].Value}");
        if (FamilyOf(match.Groups["model"].Value) != family) return (null, $"its model {match.Groups["model"].Value} is not of the {family} family");
        var clean = match.Groups["result"].Value == "CLEAN";
        if (clean && (match.Groups["scope"].Value != "FULL" || match.Groups["rest"].Value.Length > 0))
            return (null, $"'{first[(match.Groups["model"].Index + match.Groups["model"].Length + 1)..]}' is not a whole FULL CLEAN read");
        return ((match.Groups["head"].Value, clean), null);
    }

    // gpt-6.1-sol -> gpt, claude-sonnet-5.5 -> sonnet, claude-opus-5.5 -> opus; anything else is its own first word.
    internal static string FamilyOf(string model) => model.StartsWith("claude-", StringComparison.Ordinal) ? model.Split('-')[1] : model.Split('-')[0];

    static string? FileHead8(string fileName, string name, int pr, string family)
    {
        var prefix = $"{name}-{pr.ToString(CultureInfo.InvariantCulture)}-";
        var suffix = $"-{family}.txt";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal) || !fileName.EndsWith(suffix, StringComparison.Ordinal)) return null;
        var head8 = fileName[prefix.Length..^suffix.Length];
        return Head8Pattern().IsMatch(head8) ? head8 : null;
    }

    internal sealed class FolderRecords(string directory) : IRecords
    {
        public IReadOnlyList<VerdictFile> Verdicts(string repoName, int pr, string family) =>
            [.. new[] { directory, Path.Combine(directory, "processed") }.Where(Directory.Exists)
                .SelectMany(d => Directory.EnumerateFiles(d, $"{repoName}-{pr.ToString(CultureInfo.InvariantCulture)}-*-{family}.txt"))
                .Order(StringComparer.Ordinal).Select(p => new VerdictFile(p, File.ReadAllText(p)))];

        public IReadOnlyList<ClaimFile> Claims(string repoName, int pr, string head8, string family)
        {
            var path = Path.Combine(directory, "claims", $"{repoName}-{pr.ToString(CultureInfo.InvariantCulture)}-{head8}-{family}.claim");
            return File.Exists(path) ? [new(path, new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero))] : [];
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._-]+/[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepoPattern();
    [GeneratedRegex(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HeadPattern();
    [GeneratedRegex(@"\A[0-9a-f]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Head8Pattern();
    [GeneratedRegex(@"\A[a-z][a-z0-9]{0,19}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FamilyPattern();
    [GeneratedRegex(@"\AVERDICT (?<repo>[A-Za-z0-9._-]+)#(?<pr>[1-9][0-9]*) (?<head>[0-9a-f]{40}) (?<model>[A-Za-z0-9._-]+) (?:(?<scope>FULL|PARTIAL) )?(?<result>NOT CLEAN|CLEAN)(?<rest>.*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderPattern();
}
