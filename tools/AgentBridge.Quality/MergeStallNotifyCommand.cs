using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace AgentBridge.Quality;

static class MergeStallNotifyCommand
{
    const string Usage = """
          merge-stall-notify --snapshot FILE --state FILE --quality-session ID --chief-session ID
              One-shot durable merge-stall alarm to explicit current-holder session UUIDs.
              Uses the merge-stall snapshot/store and generic agent-bridge-host send only.
              Claims before sending; exit 6 from send means queued, not delivered.
              Refused/uncertain sends exit 2/HOLD without retry, fallback or claim rollback.
              No GitHub reads, watcher activation, owner paging, receipts, arm or merge.
              Optional snapshot PullRequests names blocker PR counts and ready/unarmed heads.

        """;
    sealed record Notification(string Role, string Outcome);

    [QualityCommand("merge-stall-notify", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, Send);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, int> send,
        TimeProvider? clock = null, IAlarmStateStore? store = null)
    {
        var notifications = new List<Notification>();
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i += 2)
            {
                if (args[i] is not ("--snapshot" or "--state" or "--quality-session" or "--chief-session") ||
                    i + 1 >= args.Count || string.IsNullOrWhiteSpace(args[i + 1]) ||
                    args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException();
            }
            if (options.Count != 4) throw new ArgumentException();
            var quality = options["--quality-session"];
            var chief = options["--chief-session"];
            if (!SessionId(quality) || !SessionId(chief) || quality == chief)
                throw new ArgumentException();
            var snapshot = MergeStallCommand.ReadSnapshot(options["--snapshot"]);
            var details = MergeStallCommand.Describe(snapshot);
            var decision = new MergeStallAlarm(store ?? new FileAlarmStateStore(options["--state"]), clock ?? TimeProvider.System)
                .Evaluate(snapshot.Repository, snapshot.MergeReady, snapshot.LastMergeAt);
            if (decision.Warn)
            {
                var message = $"Merge-stall alarm: https://github.com/{snapshot.Repository}/pulls has merge-ready work " +
                    $"but no merge for at least 60 minutes. {details} " +
                    "Quality/Chief: independently recheck the current heads and evidence; this is not merge authority.";
                foreach (var (role, session) in new[] { ("Quality", quality), ("Chief", chief) })
                {
                    var exit = send(["send", "--session-id", session, "--text", message]);
                    notifications.Add(new(role, exit switch { 0 => "delivered", 6 => "queued", 1 => "refused", _ => "unconfirmed" }));
                    if (exit is not (0 or 6))
                    {
                        output.WriteLine(JsonSerializer.Serialize(new
                        {
                            Hold = true,
                            Reason = "HOLD: send refused or uncertain; do not resend. Warning claim retained.",
                            decision.Warn,
                            decision.State,
                            Notifications = notifications
                        }));
                        return 2;
                    }
                }
            }
            output.WriteLine(JsonSerializer.Serialize(new { decision.Warn, decision.State, Notifications = notifications }));
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
            ArgumentException or Win32Exception or InvalidOperationException)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                Hold = true,
                Reason = $"HOLD: merge-stall notification failed ({e.GetType().Name}); no retry or claim rollback.",
                Notifications = notifications
            }));
            return 2;
        }
    }

    static bool SessionId(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;

    static int Send(IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo("agent-bridge-host")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Host send did not start.");
        var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        process.WaitForExit();
        Task.WhenAll(output, error).GetAwaiter().GetResult();
        return process.ExitCode;
    }
}
