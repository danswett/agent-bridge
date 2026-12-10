using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

internal static class PrResultReuseCommand
{
    const string Usage = """
          pr-result-reuse --snapshot FILE
          pr-result-reuse --ci-produce RUN | --ci-shadow | --ci-prove
              Offline PR-result reuse decision from supplied verified facts, not authentication.
              Prints reuse/full-run with a reason; invalid input exits 2 and requires a full run.
        """;
    internal sealed record Context(string Repository, long PullRequest, string MainTree, string MergedHead,
        string CurrentHead, string WorkflowDigest, string[] RequiredChecks, string Now, string Mode,
        bool KillSwitchClear, bool SnapshotVerified);
    internal sealed record ResultRecord(int Version, bool AttestationVerified, string Repository,
        string HeadRepository, long PullRequest, string Head, string TestedCommit, string Tree,
        string WorkflowDigest, long RunId, int Attempt, int LatestAttempt, string Event, string Status,
        string Conclusion, string CompletedAt, string ExpiresAt, Check?[] Checks);
    internal sealed record Check(string Name, string Head, long RunId, int Attempt, string Status, string Conclusion);
    internal sealed record Snapshot(Context Context, ResultRecord?[] Records);
    internal sealed record Decision(string Result, string Reason, bool WouldReuse = false);
    internal static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false, RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    [QualityCommand("pr-result-reuse", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        if (args.Count > 0 && args[0].StartsWith("--ci-", StringComparison.Ordinal)) return PrResultCi.Run(args, output);
        if (args is not ["--snapshot", var path] || string.IsNullOrWhiteSpace(path))
        {
            output.WriteLine(JsonSerializer.Serialize(new Decision("full-run", "invalid-arguments")));
            return 2;
        }
        try
        {
            var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(path), Json);
            output.WriteLine(JsonSerializer.Serialize(Evaluate(snapshot?.Context, snapshot?.Records)));
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            output.WriteLine(JsonSerializer.Serialize(new Decision("full-run", "unreadable-input")));
            return 2;
        }
    }

    internal static Decision Evaluate(Context? context, IReadOnlyList<ResultRecord?>? records)
    {
        static Decision Full(string reason) => new("full-run", reason);
        if (context is null || !context.SnapshotVerified) return Full("unverified-snapshot");
        if (!context.KillSwitchClear || context.Mode is not ("shadow" or "enforce")) return Full("disabled");
        if (records is not [ResultRecord r]) return Full("missing-or-ambiguous-record");
        if (r.Version != 1 || !r.AttestationVerified) return Full("unverified-attestation");
        if (string.IsNullOrWhiteSpace(context.Repository) || context.PullRequest <= 0 ||
            r.Repository != context.Repository || r.HeadRepository != context.Repository ||
            r.PullRequest != context.PullRequest || r.Event != "pull_request") return Full("source-identity");
        if (!Hash(context.MergedHead) || !Hash(context.CurrentHead) || !Hash(r.Head) ||
            r.Head != context.MergedHead || r.Head != context.CurrentHead || r.TestedCommit != r.Head)
            return Full("changed-or-untested-head");
        if (!Hash(context.MainTree) || !Hash(r.Tree) || context.MainTree != r.Tree) return Full("different-tree");
        if (!Hash(context.WorkflowDigest, 64) || context.WorkflowDigest != r.WorkflowDigest) return Full("different-workflow");
        if (r.RunId <= 0 || r.Attempt != 1 || r.LatestAttempt != 1) return Full("rerun-or-unknown-attempt");
        if (r.Status != "completed" || r.Conclusion != "success") return Full("incomplete-or-failed-run");
        if (!Instant(context.Now, out var now) || !Instant(r.CompletedAt, out var completed) ||
            !Instant(r.ExpiresAt, out var expiry) || completed > now || expiry <= now || expiry <= completed ||
            expiry - completed > TimeSpan.FromHours(24) || now - completed >= TimeSpan.FromHours(24))
            return Full("expired-or-invalid-clock");
        if (context.RequiredChecks is not { Length: > 0 } names || r.Checks is null ||
            names.Any(string.IsNullOrWhiteSpace) || names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            r.Checks.Length != names.Length) return Full("incomplete-check-set");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var check in r.Checks)
        {
            if (check is null || !names.Contains(check.Name, StringComparer.Ordinal) || !seen.Add(check.Name) ||
                check.Head != r.Head || check.RunId != r.RunId || check.Attempt != 1 ||
                check.Status != "completed" || check.Conclusion != "success") return Full("check-not-proven-green");
        }
        return context.Mode == "shadow" ? new("full-run", "shadow", true) : new("reuse", "eligible", true);
    }

    static bool Hash(string? value, int length = 40) => value is not null && value.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    static bool Instant(string? value, out DateTimeOffset at)
    {
        at = default;
        return value is not null && Regex.IsMatch(value,
            @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})\z",
            RegexOptions.CultureInvariant) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out at);
    }
}
