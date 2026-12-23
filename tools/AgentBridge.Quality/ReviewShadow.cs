using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// Gap 1 S6 prep, dark: a shadow of the watcher's reader loop. Each claim it writes (repo-pr-head8-family.claim) is a decision
/// to launch that family's reader for that head. review-need, evaluated from the same verdict folder as it stood just before
/// that moment, should also launch it. Every comparison is appended to shadow/YYYY-MM-DD.txt, and shadow/compared.tsv
/// remembers it, so a re-run only adds new decisions. The watcher may launch a head's families at different times (capacity),
/// so each family is judged on its own. A head agrees when all its decisions do; the streak counts agreeing heads since the
/// last disagreeing one, toward Eng's cutover bar of parity across 50 heads. Read-only on verdicts and claims: never launches,
/// claims, posts or arms.
/// </summary>
static partial class ReviewNeed
{
    internal const string ShadowUsage = """
          review-shadow --repo owner/name --verdicts DIR [--families gpt,sonnet] [--since-hours H] [--claim-minutes M]
                        [--relay [--host PATH]]
              Compares each reader the watcher's loop launched (a claim in DIR/claims) with whether review-need would have
              launched that family just before, from DIR's verdicts and claims as they stood then. Appends every comparison to
              DIR/shadow/YYYY-MM-DD.txt, remembers it in DIR/shadow/compared.tsv, and prints the counts and the streak of
              agreeing heads; a decision for a head no verdict names yet waits for a later run. With --relay, each such head
              whose required families all have a final verdict in DIR is also read once from the relay's review records
              through this session's host (agent-bridge-host review read), and each family's state must match: logged to
              DIR/shadow/relay-YYYY-MM-DD.txt and DIR/shadow/relay.tsv (per family), with its own streak over the heads read
              for every family now required; a relay that cannot answer stops the pass, and the heads not yet read are read
              next run.
              Read-only on verdicts, claims and records; never launches, claims, posts or arms.

        """;

    internal sealed record Decision(int Pr, string Head8, string Family, DateTimeOffset At, string Path);

    internal sealed record ShadowResult(Decision Decision, string? Head, bool Agree, string Detail);

    [QualityCommand("review-shadow", ShadowUsage, 12)]
    static int DispatchShadow(IReadOnlyList<string> args, TextWriter output) => RunShadow(args, output, host => new HostRelay(host));

    internal static int RunShadow(IReadOnlyList<string> args, TextWriter output, Func<string, IRelay> relayAt)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--relay" && options.TryAdd("relay", "")) continue;
            if (args[i] is not ("--repo" or "--verdicts" or "--families" or "--since-hours" or "--claim-minutes" or "--host")) throw new ArgumentException($"Unexpected argument '{args[i]}'.");
            var flag = args[i];
            if (i + 1 == args.Count || !options.TryAdd(flag[2..], args[++i])) throw new ArgumentException($"{flag} needs one value.");
        }
        var repo = options.GetValueOrDefault("repo") ?? throw new ArgumentException("review-shadow needs --repo.");
        var directory = options.GetValueOrDefault("verdicts") ?? throw new ArgumentException("review-shadow needs --verdicts.");
        if (!RepoPattern().IsMatch(repo)) throw new ArgumentException("--repo must be owner/name.");
        if (!Directory.Exists(directory)) throw new ArgumentException($"No verdict folder at {directory}.");
        if (options.ContainsKey("host") && !options.ContainsKey("relay")) throw new ArgumentException("--host is only read with --relay.");
        var families = (options.GetValueOrDefault("families") ?? "gpt,sonnet").Split(',');
        if (families.Any(f => !FamilyPattern().IsMatch(f)) || families.Distinct(StringComparer.Ordinal).Count() != families.Length)
            throw new ArgumentException("--families must be distinct lowercase names, comma-separated.");
        int Positive(string name, int fallback) => !options.TryGetValue(name, out var v) ? fallback
            : int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : throw new ArgumentException($"--{name} must be a positive number.");
        var since = DateTimeOffset.UtcNow.AddHours(-Positive("since-hours", 48));
        var claimLife = TimeSpan.FromMinutes(Positive("claim-minutes", 120));

        var shadow = Directory.CreateDirectory(Path.Combine(directory, "shadow")).FullName;
        var statePath = Path.Combine(shadow, "compared.tsv");
        var state = File.Exists(statePath) ? File.ReadAllLines(statePath).Where(l => l.Length > 0).Select(l => l.Split('\t')).Where(p => p.Length == 3).ToList() : [];
        var seen = state.Select(p => p[0]).ToHashSet(StringComparer.Ordinal);
        var name = repo.Split('/')[1];
        // Keys are repo|pr|head8|family|ticks (or never): one folder may hold several repositories' records.
        string Key(Decision d, bool never = false) => string.Join('|', repo, d.Pr.ToString(CultureInfo.InvariantCulture), d.Head8, d.Family,
            never ? "never" : d.At.UtcTicks.ToString(CultureInfo.InvariantCulture));
        var now = DateTimeOffset.UtcNow;
        var decisions = Decisions(directory, name, families);
        var judged = decisions.Where(d => d.At >= since && !seen.Contains(Key(d)))
            .Select(d => (Key: Key(d), Result: Compare(repo, d, families, directory, claimLife, decisions))).ToList();
        // A decision whose head no verdict names yet cannot be judged; it is counted as waiting and judged on a later run.
        var waiting = judged.Count(r => r.Result.Head is null);
        var results = judged.Where(r => r.Result.Head is not null).ToList();
        // The other direction: a required family the watcher never launched for a head it did launch for, which review-need
        // said needed a read once that head's first launch was a claim's life old (launches may be staggered), judged as the
        // records stood then, unless the watcher has since launched for a newer head of the same pull request (a push superseded it).
        foreach (var head in decisions.GroupBy(d => (d.Pr, d.Head8)).Where(g => g.Any(d => d.At >= since) && now - g.Min(d => d.At) >= claimLife
            && !decisions.Any(d => d.Pr == g.Key.Pr && d.Head8 != g.Key.Head8 && d.At > g.Max(x => x.At))))
        {
            foreach (var family in families.Where(f => head.All(d => d.Family != f)))
            {
                var never = new Decision(head.Key.Pr, head.Key.Head8, family, head.Min(d => d.At), "");
                if (seen.Contains(Key(never, never: true))
                    || Compare(repo, never with { At = never.At + claimLife }, families, directory, claimLife, decisions) is not { Head: not null, Agree: true } missed) continue;
                results.Add((Key(never, never: true), new(never, missed.Head, false, "needs it; the watcher never launched it")));
            }
        }
        foreach (var day in results.Select(r => r.Result).GroupBy(r => r.Decision.At.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
            File.AppendAllLines(Path.Combine(shadow, day.Key + ".txt"), day.Select(r =>
                $"{r.Decision.At.UtcDateTime:O} {repo}#{r.Decision.Pr}@{r.Head}/{r.Decision.Family} {(r.Agree ? "AGREE" : "DISAGREE")}{(r.Detail.Length == 0 ? "" : ": review-need " + r.Detail)}"));
        var added = results.Select(r => new[] { r.Key, r.Result.Decision.At.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), r.Result.Agree ? "agree" : "disagree" }).ToList();
        File.AppendAllLines(statePath, added.Select(a => string.Join('\t', a)));
        state.AddRange(added);
        // A head (repo|pr|head8) of this repository agrees when every decision for it does; heads are ordered by their latest decision.
        var heads = state.Where(p => p[0].StartsWith(repo + "|", StringComparison.Ordinal)).GroupBy(p => string.Join('|', p[0].Split('|')[..3]))
            .Select(g => (Last: g.Select(p => p[1]).Max(StringComparer.Ordinal)!, Agree: g.All(p => p[2] == "agree"), Count: g.Count())).OrderBy(h => h.Last, StringComparer.Ordinal).ToList();
        var streak = heads.AsEnumerable().Reverse().TakeWhile(h => h.Agree).Count();
        output.WriteLine($"compared now: {results.Count} decisions ({results.Count(r => !r.Result.Agree)} disagree); all: {heads.Sum(h => h.Count)} decisions, {heads.Count} heads ({heads.Count(h => !h.Agree)} disagree); agreeing heads in a row: {streak}{(waiting == 0 ? "" : $"; waiting for a verdict naming the head: {waiting} decisions")}");
        foreach (var r in results.Select(r => r.Result).Where(r => !r.Agree)) output.WriteLine($"DISAGREE {repo}#{r.Decision.Pr}@{r.Head}/{r.Decision.Family} at {r.Decision.At.UtcDateTime:O}: review-need {r.Detail}");
        if (options.ContainsKey("relay")) CompareRelay(repo, directory, shadow, families, claimLife, since, now, decisions, relayAt(options.GetValueOrDefault("host") ?? "agent-bridge-host"), output);
        return 0;
    }

    /// <summary>Each launched-for head whose required families all have a final verdict in the folder, read from the relay until
    /// each family is recorded (keys repo|pr|head8|family): every family's state must match. A relay that cannot answer stops the
    /// pass; the heads read before it keep their results, and the rest are read next run.</summary>
    static void CompareRelay(string repo, string directory, string shadow, IReadOnlyList<string> families, TimeSpan claimLife, DateTimeOffset since,
        DateTimeOffset now, IReadOnlyList<Decision> decisions, IRelay relay, TextWriter output)
    {
        var statePath = Path.Combine(shadow, "relay.tsv");
        var state = File.Exists(statePath) ? File.ReadAllLines(statePath).Where(l => l.Length > 0).Select(l => l.Split('\t')).Where(p => p.Length == 3).ToList() : [];
        var seen = state.Select(p => p[0]).ToHashSet(StringComparer.Ordinal);
        var name = repo.Split('/')[1];
        var added = new List<string[]>();
        var lines = new List<string>();
        string? unavailable = null;
        foreach (var (pr, head8) in decisions.Where(d => d.At >= since).Select(d => (d.Pr, d.Head8)).Distinct())
        {
            string Key(string family) => string.Join('|', repo, pr.ToString(CultureInfo.InvariantCulture), head8, family);
            if (families.All(f => seen.Contains(Key(f))) || FullHead(directory, name, pr, head8) is not { } head) continue;
            var files = Evaluate(repo, pr, head, families, new FolderRecords(directory), now, claimLife);
            if (files.Any(f => f.State is not (State.Clean or State.NotClean))) continue;
            var answer = relay.Read(repo, pr, head);
            if (answer.Records is not { } records) { unavailable = answer.Error ?? "no answer"; break; }
            var pairs = EvaluateRelay(repo, pr, head, families, records).Zip(files, (r, f) => (Relay: r, Files: f)).Where(x => !seen.Contains(Key(x.Files.Family))).ToList();
            var differ = pairs.Where(x => x.Relay.State != x.Files.State)
                .Select(x => $"{x.Files.Family} files={Name(x.Files.State)} relay={Name(x.Relay.State)}{(x.Relay.Why is null ? "" : " (" + x.Relay.Why + ")")}").ToList();
            added.AddRange(pairs.Select(x => new[] { Key(x.Files.Family), now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), x.Relay.State == x.Files.State ? "agree" : "disagree" }));
            lines.Add($"{now.UtcDateTime:O} {repo}#{pr}@{head} RELAY {(differ.Count == 0 ? "AGREE" : "DISAGREE: " + string.Join("; ", differ))}");
        }
        if (lines.Count > 0) File.AppendAllLines(Path.Combine(shadow, $"relay-{now.UtcDateTime:yyyy-MM-dd}.txt"), lines);
        File.AppendAllLines(statePath, added.Select(a => string.Join('\t', a)));
        state.AddRange(added);
        // A head (repo|pr|head8) counts once every family required now is recorded for it, and agrees when each of those does; a
        // head recorded for fewer families (an earlier, narrower run) waits. Heads are ordered by their latest comparison.
        var recorded = state.Where(p => p[0].StartsWith(repo + "|", StringComparison.Ordinal)).GroupBy(p => string.Join('|', p[0].Split('|')[..3]))
            .Select(g => g.Where(p => families.Contains(p[0].Split('|')[3])).ToList()).ToList();
        var partial = recorded.Count(g => g.Select(p => p[0].Split('|')[3]).Distinct().Count() < families.Count);
        var mine = recorded.Where(g => g.Select(p => p[0].Split('|')[3]).Distinct().Count() == families.Count)
            .Select(g => (Last: g.Select(p => p[1]).Max(StringComparer.Ordinal)!, Agree: g.All(p => p[2] == "agree"))).OrderBy(h => h.Last, StringComparer.Ordinal).ToList();
        output.WriteLine($"relay: compared now: {lines.Count} heads ({lines.Count(l => l.Contains("RELAY DISAGREE", StringComparison.Ordinal))} disagree){(unavailable is null ? "" : $"; stopped, the relay could not answer: {unavailable}")}; all: {mine.Count} heads ({mine.Count(h => !h.Agree)} disagree); agreeing heads in a row: {mine.AsEnumerable().Reverse().TakeWhile(h => h.Agree).Count()}{(partial == 0 ? "" : $"; not yet read for every family: {partial} heads")}");
        foreach (var line in lines.Where(l => l.Contains("RELAY DISAGREE", StringComparison.Ordinal))) output.WriteLine(line);
    }

    /// <summary>The 40-hex head a verdict for this pull request names, starting with head8; null while none does.</summary>
    static string? FullHead(string directory, string name, int pr, string head8) =>
        Directory.EnumerateFiles(directory, $"{name}-{pr.ToString(CultureInfo.InvariantCulture)}-{head8}-*.txt")
            .Concat(Directory.Exists(Path.Combine(directory, "processed")) ? Directory.EnumerateFiles(Path.Combine(directory, "processed"), $"{name}-{pr.ToString(CultureInfo.InvariantCulture)}-{head8}-*.txt") : [])
            .Select(p => HeaderPattern().Match(File.ReadLines(p).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? ""))
            .Where(m => m.Success && m.Groups["repo"].Value == name && m.Groups["pr"].Value == pr.ToString(CultureInfo.InvariantCulture))
            .Select(m => m.Groups["head"].Value).FirstOrDefault(h => h.StartsWith(head8, StringComparison.Ordinal));


    /// <summary>The watcher's launch decisions: one per claim of a required family, wherever under claims/ it now lies.</summary>
    internal static IReadOnlyList<Decision> Decisions(string directory, string name, IReadOnlyList<string> families)
    {
        var claims = Path.Combine(directory, "claims");
        if (!Directory.Exists(claims)) return [];
        // Claims moved aside later (claims/stale-*, sometimes renamed -HHMM) were launches all the same.
        var pattern = new Regex($@"\A{Regex.Escape(name)}-(?<pr>[1-9][0-9]*)-(?<head8>[0-9a-f]{{8}})-(?<family>[a-z][a-z0-9]{{0,19}})(?:-[0-9]{{1,6}})?\.claim\z", RegexOptions.CultureInvariant);
        return [.. Directory.EnumerateFiles(claims, $"{name}-*.claim", SearchOption.AllDirectories).Select(p => (Match: pattern.Match(Path.GetFileName(p)), Path: p))
            .Where(c => c.Match.Success && families.Contains(c.Match.Groups["family"].Value))
            .Select(c => new Decision(int.Parse(c.Match.Groups["pr"].Value, CultureInfo.InvariantCulture), c.Match.Groups["head8"].Value,
                c.Match.Groups["family"].Value, new DateTimeOffset(File.GetLastWriteTimeUtc(c.Path), TimeSpan.Zero), c.Path))
            .OrderBy(d => d.At)];
    }

    /// <summary>review-need as of just before the decision, from records written before it; null head while no verdict names it yet.</summary>
    internal static ShadowResult Compare(string repo, Decision decision, IReadOnlyList<string> families, string directory, TimeSpan claimLife, IReadOnlyList<Decision> launches)
    {
        var name = repo.Split('/')[1];
        var records = new AsOf(new FolderRecords(directory), decision.At, launches);
        var head = FullHead(directory, name, decision.Pr, decision.Head8);
        if (head is null) return new(decision, null, false, "");
        var need = Evaluate(repo, decision.Pr, head, [decision.Family], records, decision.At, claimLife)[0];
        return new(decision, head, need.Launch, need.Launch ? "" : $"says {Name(need.State)} where the watcher launched it:{(need.Record is null ? "" : " " + Path.GetFileName(need.Record))}{(need.Why is null ? "" : " (" + need.Why + ")")}");
    }

    /// <summary>The records as they stood at a moment: only files last written before it. Claims are the launches written before
    /// it whose claim is still claims/repo-pr-head8-family.claim, the one name review-need's folder source reads; one moved aside
    /// (claims/stale-*) or renamed (-HHMM) was declared dead, and the watcher's relaunch follows that, so it is not a live claim.
    /// review-need's claim life decides whether one still held.</summary>
    sealed class AsOf(IRecords inner, DateTimeOffset at, IReadOnlyList<Decision> launches) : IRecords
    {
        static bool Before(string path, DateTimeOffset at) => new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) < at;
        public IReadOnlyList<VerdictFile> Verdicts(string repoName, int pr, string family) => [.. inner.Verdicts(repoName, pr, family).Where(v => Before(v.Path, at))];
        public IReadOnlyList<ClaimFile> Claims(string repoName, int pr, string head8, string family) =>
            [.. launches.Where(d => d.Pr == pr && d.Head8 == head8 && d.Family == family && d.At < at
                && Path.GetFileName(Path.GetDirectoryName(d.Path)) == "claims"
                && Path.GetFileName(d.Path) == $"{repoName}-{pr.ToString(CultureInfo.InvariantCulture)}-{head8}-{family}.claim").Select(d => new ClaimFile(d.Path, d.At))];
    }
}
