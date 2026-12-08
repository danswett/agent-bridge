using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ThreadBlockedCommand
{
    const string Usage = """
          thread-blocked --snapshot FILE --state FILE --quality-session-id UUID [--chief-session-id UUID]
              One-shot thread-only green PR requests to explicitly supplied current role holders
              through agent-bridge-host send --session-id. No builder/Engineering fallback.
              Complete head-pinned snapshot required; supplied evidence is not authenticated.
              Quality immediately and after 30 minutes; optional Chief at 60, then hourly.
              Persist per-head clocks and attempt windows before sending; new heads start fresh.
              Exit 0 = delivered/not eligible/suppressed, 6 = queued, 1 = refused, 2 = HOLD.
              No retries, receipts, thread mutations, arming, merging or watcher activation.

        """;
    sealed record Snapshot(
        [property: JsonRequired] string Repository, [property: JsonRequired] int PullRequest,
        [property: JsonRequired] string Head, [property: JsonRequired] string EvidenceHead,
        [property: JsonRequired] bool Open, [property: JsonRequired] bool Draft,
        [property: JsonRequired] bool Held, [property: JsonRequired] bool Mergeable,
        [property: JsonRequired] bool CiGreen, [property: JsonRequired] bool MergeRuleGreen,
        [property: JsonRequired] bool QualityGateGreen, [property: JsonRequired] bool CleanReceipts,
        [property: JsonRequired] string[] ReceiptHeads, [property: JsonRequired] string[] MissingFamilies,
        [property: JsonRequired] int UnresolvedThreads, [property: JsonRequired] string[] OtherBlockers);

    static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    [QualityCommand("thread-blocked", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<ProcessStartInfo, int>? send = null, TimeProvider? clock = null)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i += 2)
            {
                if (args[i] is not ("--snapshot" or "--state" or "--quality-session-id" or "--chief-session-id") || i + 1 >= args.Count ||
                    string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                    !options.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException("Expected unique --snapshot, --state, --quality-session-id and optional --chief-session-id.");
            }
            if (!options.ContainsKey("--snapshot") || !options.ContainsKey("--state") ||
                !options.ContainsKey("--quality-session-id") ||
                !Guid.TryParseExact(options["--quality-session-id"], "D", out var holder) || holder == Guid.Empty)
                throw new ArgumentException("The current Quality holder's session UUID is required.");
            Guid? chief = null;
            if (options.TryGetValue("--chief-session-id", out var target))
            {
                if (!Guid.TryParseExact(target, "D", out var chiefId) || chiefId == Guid.Empty || chiefId == holder)
                    throw new ArgumentException("A distinct current Chief holder's session UUID is required.");
                chief = chiefId;
            }
            var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(options["--snapshot"]), Json) ??
                throw new InvalidDataException("Missing thread-blocked snapshot.");
            static bool Sha(string value) => Regex.IsMatch(value, @"\A[a-f0-9]{40}\z", RegexOptions.CultureInvariant);
            if (!Regex.IsMatch(snapshot.Repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant) ||
                snapshot.PullRequest <= 0 || !Sha(snapshot.Head) || !Sha(snapshot.EvidenceHead) ||
                snapshot.UnresolvedThreads < 0)
                throw new InvalidDataException("Invalid repository, PR, head or thread count.");
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            var key = $"{snapshot.Repository.ToLowerInvariant()}/thread-only/{snapshot.PullRequest}@{snapshot.Head}";
            var store = new FileAlarmStateStore(options["--state"]);
            if (!snapshot.Open || snapshot.Draft || snapshot.Held || !snapshot.Mergeable ||
                !snapshot.CiGreen || !snapshot.MergeRuleGreen || !snapshot.QualityGateGreen || !snapshot.CleanReceipts ||
                snapshot.EvidenceHead != snapshot.Head || snapshot.ReceiptHeads.Length == 0 ||
                snapshot.ReceiptHeads.Any(head => head != snapshot.Head) || snapshot.MissingFamilies.Length != 0 ||
                snapshot.UnresolvedThreads == 0 || snapshot.OtherBlockers.Length != 0)
            {
                if (chief is not null)
                    store.Update(key, old => ((old ?? new AlarmWindow(now)) with { Inactive = true }, false));
                output.WriteLine(JsonSerializer.Serialize(new { Result = "not-thread-only", snapshot.Head }));
                return 0;
            }
            var decision = store.Update(key, old =>
            {
                var state = old ?? new AlarmWindow(now);
                if (state.Inactive) state = state with { FirstSeenAt = now, Inactive = false };
                var escalate = chief is not null && now - state.FirstSeenAt >= TimeSpan.FromMinutes(60);
                // The first Chief window starts at first-seen + 60, not an hour after the last Quality attempt.
                var due = state.LastWarningAt is null ||
                    (escalate && state.LastWarningAt < state.FirstSeenAt.AddMinutes(60)) ||
                    now - state.LastWarningAt >= TimeSpan.FromMinutes(escalate ? 60 : 30);
                return (due ? state with { LastWarningAt = now } : state, (Claimed: due, Escalate: escalate));
            });
            if (!decision.Claimed)
            {
                output.WriteLine(JsonSerializer.Serialize(new { Result = "suppressed", snapshot.Head }));
                return 0;
            }
            var role = decision.Escalate ? "Chief" : "Quality";
            if (decision.Escalate) holder = chief!.Value;
            var age = decision.Escalate ? "Same head still thread-blocked after at least 60 minutes.\n" : "";
            var message = $"{role} THREAD TRIAGE REQUEST: https://github.com/{snapshot.Repository}/pull/{snapshot.PullRequest}\n" +
                age +
                $"Head: {snapshot.Head}\nOnly blocker: {snapshot.UnresolvedThreads} unresolved review thread(s); " +
                "supplied CI, merge-rule, quality-gate and exact-head CLEAN receipts are green.\n" +
                "Independently recheck the current head, evidence and authority before triaging. " +
                "This request grants no permission to post receipts, arm or merge.";
            var start = new ProcessStartInfo("agent-bridge-host")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "send", "--session-id", holder.ToString("D"), "--text", message })
                start.ArgumentList.Add(arg);
            // Claim before the effect: a crash, refusal or uncertain send must not cause a blind duplicate.
            var exit = (send ?? Send)(start);
            var result = exit switch { 0 => "delivered", 6 => "queued", _ => "HOLD" };
            output.WriteLine(JsonSerializer.Serialize(new
            {
                Result = result,
                snapshot.Head,
                Role = role,
                SessionId = holder,
                Reason = exit is 0 or 6 ? null : "Host send refused or unconfirmed; do not retry or reroute."
            }));
            return exit is 0 or 1 or 2 or 6 ? exit : 2;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or Win32Exception or NotSupportedException)
        {
            output.WriteLine(JsonSerializer.Serialize(new { Result = "HOLD", Reason = e.Message }));
            return 2;
        }
    }

    static int Send(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new IOException("Could not start host send; do not retry blindly.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Task.WhenAll(stdout, stderr).GetAwaiter().GetResult();
        return process.ExitCode;
    }
}
