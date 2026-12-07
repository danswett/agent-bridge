using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

sealed record ArmedBlockedSnapshot(
    [property: JsonRequired] string Repository,
    [property: JsonRequired] int PullRequest,
    [property: JsonRequired] string Head,
    [property: JsonRequired] bool Armed,
    [property: JsonRequired] string MergeStateStatus,
    [property: JsonRequired] string MergeRuleHead,
    [property: JsonRequired] string MergeRuleState,
    [property: JsonRequired] DateTimeOffset? MergeRuleSucceededAt,
    [property: JsonRequired] string[] BlockingReasons);

sealed record ArmedBlockedDecision(bool Warn, string Message);

sealed class ArmedBlockedAlarm(IAlarmStateStore store, TimeProvider clock)
{
    public ArmedBlockedDecision Evaluate(ArmedBlockedSnapshot snapshot)
    {
        var now = clock.GetUtcNow();
        if (snapshot.Repository is null ||
            !Regex.IsMatch(snapshot.Repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z") ||
            snapshot.Repository.Split('/').Any(part => part is "." or "..") || snapshot.PullRequest <= 0 ||
            !Head(snapshot.Head) || !Head(snapshot.MergeRuleHead) ||
            snapshot.MergeStateStatus is not ("BLOCKED" or "CLEAN" or "DIRTY" or "UNKNOWN" or "UNSTABLE" or "BEHIND" or "DRAFT" or "HAS_HOOKS") ||
            snapshot.MergeRuleState is not ("SUCCESS" or "FAILURE" or "PENDING" or "ERROR" or "UNKNOWN") ||
            snapshot.MergeRuleSucceededAt > now || snapshot.MergeRuleSucceededAt == default(DateTimeOffset) ||
            snapshot.MergeRuleState == "SUCCESS" && snapshot.MergeRuleSucceededAt is null ||
            snapshot.BlockingReasons is null ||
            snapshot.BlockingReasons.Any(reason => reason is not ("threads" or "conflict" or "required-check" or "hold")))
            throw new ArgumentException("Invalid armed-blocked evidence.");
        var eligible = snapshot.Armed && snapshot.MergeStateStatus == "BLOCKED" &&
            snapshot.MergeRuleState == "SUCCESS" && snapshot.MergeRuleHead == snapshot.Head;
        if (eligible && snapshot.BlockingReasons.Length == 0)
            throw new ArgumentException("Missing blocking reason.");
        var message = $"Armed PR https://github.com/{snapshot.Repository}/pull/{snapshot.PullRequest} " +
            $"at {snapshot.Head} remains BLOCKED after merge-rule SUCCESS: {string.Join(", ", snapshot.BlockingReasons.Distinct())}.";
        var key = $"{snapshot.Repository.ToLowerInvariant()}/armed-blocked/{snapshot.PullRequest}@{snapshot.Head}";
        return store.Update(key, previous =>
        {
            var state = previous ?? new AlarmWindow(eligible ? snapshot.MergeRuleSucceededAt!.Value : now);
            if (!eligible && now > state.FirstSeenAt) state = state with { FirstSeenAt = now };
            var warn = eligible && now - state.FirstSeenAt >= TimeSpan.FromMinutes(30) &&
                now - snapshot.MergeRuleSucceededAt >= TimeSpan.FromMinutes(30) &&
                (state.LastWarningAt is null || now - state.LastWarningAt >= TimeSpan.FromMinutes(30));
            if (warn) state = state with { LastWarningAt = now };
            return (state, new ArmedBlockedDecision(warn, message));
        });
    }

    static bool Head(string? head) => head is not null && Regex.IsMatch(head, @"\A[0-9a-f]{40}\z");
}

static class ArmedBlockedCommand
{
    const string Usage = """
          armed-blocked --snapshot FILE --state FILE --quality-session UUID
              One-shot armed/BLOCKED warning 30 minutes after merge-rule SUCCESS
              on the same head. Snapshot fields: Repository, PullRequest, Head, Armed,
              MergeStateStatus, MergeRuleHead, MergeRuleState, MergeRuleSucceededAt,
              BlockingReasons (threads, conflict, required-check, hold). All are required.
              Uses the existing durable alarm store and host send --session-id; no GitHub
              reads, owner fallback, retries, comments, statuses, arming or merging.
              Supply the current Quality holder's session UUID, never a name or node.
              Exit 0: no warning or delivered; 6: queued, not delivered; 2: HOLD.

        """;

    [QualityCommand("armed-blocked", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, TimeProvider? clock = null,
        Func<string, string, int>? send = null)
    {
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i += 2)
            {
                if (args[i] is not ("--snapshot" or "--state" or "--quality-session") || i + 1 >= args.Count ||
                    string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                    !options.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException("Invalid armed-blocked options.");
            }
            if (options.Count != 3 || !Guid.TryParseExact(options["--quality-session"], "D", out var session) ||
                session == Guid.Empty || session.ToString("D") != options["--quality-session"])
                throw new ArgumentException("Current Quality session UUID is required.");
            var snapshot = JsonSerializer.Deserialize<ArmedBlockedSnapshot>(File.ReadAllText(options["--snapshot"])) ??
                throw new InvalidDataException("Missing armed-blocked snapshot.");
            var decision = new ArmedBlockedAlarm(new FileAlarmStateStore(options["--state"]), clock ?? TimeProvider.System)
                .Evaluate(snapshot);
            // Claim before sending: an interrupted/uncertain send must not be blindly repeated by the next one-shot run.
            int? hostExit = decision.Warn ? (send ?? Send)(session.ToString("D"), decision.Message) : null;
            var hold = hostExit is not (null or 0 or 6);
            output.WriteLine(JsonSerializer.Serialize(new { decision.Warn, decision.Message, QualitySession = session,
                HostExit = hostExit, Hold = hold, Reason = hold ? "HOLD: host notification refused or unconfirmed; do not resend." :
                    hostExit == 6 ? "Queued, not delivery confirmation." : hostExit == 0 ? "Delivered." : "No warning due." }));
            return hold ? 2 : hostExit == 6 ? 6 : 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or ArgumentException or Win32Exception or InvalidOperationException)
        {
            output.WriteLine(JsonSerializer.Serialize(new { Hold = true,
                Reason = "HOLD: armed-blocked evidence, state or notification unavailable; a claim may exist, do not resend." }));
            return 2;
        }
    }

    static int Send(string session, string message)
    {
        var start = new ProcessStartInfo("agent-bridge-host")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in new[] { "send", "--session-id", session, "--text", message }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Host notification did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Task.WhenAll(output, error).GetAwaiter().GetResult();
        return process.ExitCode;
    }
}
