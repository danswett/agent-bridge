using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

sealed record MergeStallDecision(bool Warn, AlarmWindow State);

sealed class MergeStallAlarm(IAlarmStateStore store, TimeProvider clock)
{
    public MergeStallDecision Evaluate(string repository, bool mergeReady, DateTimeOffset? latestMergeAt)
    {
        if (repository is null || !Regex.IsMatch(repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Repository must be owner/repo.");
        var now = clock.GetUtcNow();
        if (latestMergeAt > now || latestMergeAt == default(DateTimeOffset))
            throw new ArgumentException("LastMergeAt must be a real timestamp not later than the clock.");
        return store.Update(repository.ToLowerInvariant() + "/merge-stall", previous =>
        {
            var state = previous ?? new AlarmWindow(now);
            if (latestMergeAt is { } merge && (state.LastMergeAt is null || merge > state.LastMergeAt))
                state = state with { LastMergeAt = merge };
            var warn = mergeReady && now - (state.LastMergeAt ?? state.FirstSeenAt) >= TimeSpan.FromMinutes(60) &&
                (state.LastWarningAt is null || now - state.LastWarningAt >= TimeSpan.FromMinutes(60));
            if (warn) state = state with { LastWarningAt = now };
            return (state, new MergeStallDecision(warn, state));
        });
    }
}

static class MergeStallCommand
{
    const string Usage = """
          merge-stall --snapshot FILE --state FILE
              Offline one-shot merge-stall warning claim; no GitHub reads, routing or authority.
              Snapshot requires Repository (owner/repo), MergeReady (boolean), LastMergeAt
              (ISO timestamp or explicit null). Warn after 60 minutes without a merge when ready;
              unknown history starts a durable observation clock, never a fabricated merge.
              State is versioned, keyed and atomically updated; warnings repeat no sooner than
              60 minutes. Invalid evidence, corrupt/busy/unwritable state exits 2/HOLD.
              Optional PullRequests adds overlapping blocker PR counts and exact-head
              merge-ready-but-unarmed identities; absent details are explicitly unavailable.

        """;
    internal sealed record Snapshot([property: JsonRequired] string Repository,
        [property: JsonRequired] bool MergeReady, [property: JsonRequired] DateTimeOffset? LastMergeAt,
        PullRequest[]? PullRequests = null);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record PullRequest(
        [property: JsonRequired] int Number, [property: JsonRequired] string Head,
        [property: JsonRequired] int UnresolvedThreads, [property: JsonRequired] string[] MissingFamilies,
        [property: JsonRequired] bool CiRed, [property: JsonRequired] bool Conflicts,
        [property: JsonRequired] bool Held, [property: JsonRequired] bool MergeReady, [property: JsonRequired] bool Armed);

    static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true
    };

    internal static Snapshot ReadSnapshot(string path)
    {
        var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(path), Json) ??
            throw new InvalidDataException("Missing merge-stall snapshot.");
        if (snapshot.PullRequests is { } prs)
        {
            var numbers = new HashSet<int>();
            foreach (var pr in prs)
            {
                if (pr is null || pr.Number <= 0 || !numbers.Add(pr.Number) ||
                    !Regex.IsMatch(pr.Head, @"\A[a-f0-9]{40}\z", RegexOptions.CultureInvariant) ||
                    pr.UnresolvedThreads < 0 || pr.MissingFamilies.Any(string.IsNullOrWhiteSpace) ||
                    (pr.MergeReady && (pr.UnresolvedThreads > 0 || pr.MissingFamilies.Length > 0 || pr.CiRed || pr.Conflicts || pr.Held)))
                    throw new InvalidDataException("Invalid or contradictory merge-stall PR details.");
            }
            if (snapshot.MergeReady != prs.Any(pr => pr.MergeReady))
                throw new InvalidDataException("MergeReady must agree with the supplied PR set.");
        }
        return snapshot;
    }

    internal static string Describe(Snapshot snapshot)
    {
        if (snapshot.PullRequests is not { } prs) return "Blocker/PR details unavailable (legacy snapshot).";
        var unarmed = prs.Where(pr => pr.MergeReady && !pr.Armed).OrderBy(pr => pr.Number)
            .Select(pr => $"{pr.Number}@{pr.Head}").ToArray();
        return $"Blockers (overlapping PR counts): threads={prs.Count(pr => pr.UnresolvedThreads > 0)}; " +
            $"missing receipt family={prs.Count(pr => pr.MissingFamilies.Length > 0)}; CI red={prs.Count(pr => pr.CiRed)}; " +
            $"conflicts={prs.Count(pr => pr.Conflicts)}; hold={prs.Count(pr => pr.Held)}. " +
            $"Merge-ready-but-unarmed: {(unarmed.Length == 0 ? "none" : string.Join(", ", unarmed))}.";
    }

    [QualityCommand("merge-stall", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, TimeProvider? clock = null)
    {
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i += 2)
            {
                if (args[i] is not ("--snapshot" or "--state") || i + 1 >= args.Count ||
                    string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                    !options.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException("Expected merge-stall --snapshot FILE --state FILE.");
            }
            if (options.Count != 2) throw new ArgumentException("Expected merge-stall --snapshot FILE --state FILE.");
            var snapshot = ReadSnapshot(options["--snapshot"]);
            var details = Describe(snapshot);
            var alarm = new MergeStallAlarm(new FileAlarmStateStore(options["--state"]), clock ?? TimeProvider.System);
            var decision = alarm.Evaluate(snapshot.Repository, snapshot.MergeReady, snapshot.LastMergeAt);
            output.WriteLine(JsonSerializer.Serialize(new { decision.Warn, decision.State, Details = details }));
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            output.WriteLine(JsonSerializer.Serialize(new { Hold = true, Reason = $"HOLD: {e.Message}" }));
            return 2;
        }
    }
}
