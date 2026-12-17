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

        """;
    internal sealed record Snapshot([property: JsonRequired] string Repository,
        [property: JsonRequired] bool MergeReady, [property: JsonRequired] DateTimeOffset? LastMergeAt);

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
            var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(options["--snapshot"])) ??
                throw new InvalidDataException("Missing merge-stall snapshot.");
            var alarm = new MergeStallAlarm(new FileAlarmStateStore(options["--state"]), clock ?? TimeProvider.System);
            output.WriteLine(JsonSerializer.Serialize(alarm.Evaluate(snapshot.Repository, snapshot.MergeReady, snapshot.LastMergeAt)));
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            output.WriteLine(JsonSerializer.Serialize(new { Hold = true, Reason = $"HOLD: {e.Message}" }));
            return 2;
        }
    }
}
