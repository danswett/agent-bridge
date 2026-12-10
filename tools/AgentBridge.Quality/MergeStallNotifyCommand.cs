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
              Validates all <=4096-character parts before claim; all parts are required.
              More than six parts per holder is capacity HOLD before any claim or send.

        """;
    const int MaxText = 4096; // agent-bridge-host send's UTF-16 character limit.
    const int MaxParts = 6; // LiteSendLimits permits six attempts per caller/session pair per minute.
    sealed record Notification(string Role, int Part, int Parts, string Outcome);

    static string[] Messages(MergeStallCommand.Snapshot snapshot)
    {
        var prefix = $"Merge-stall alarm: https://github.com/{snapshot.Repository}/pulls has merge-ready work " +
            "but no merge for at least 60 minutes. ";
        const string suffix = " Quality/Chief: independently recheck the current heads and evidence; this is not merge authority.";
        var details = MergeStallCommand.Describe(snapshot);
        var message = prefix + details + suffix;
        if (message.Length <= MaxText) return [message];
        // Reserve the largest possible part numbers before packing indivisible number@head entries.
        var capacity = MaxText - prefix.Length - suffix.Length - "(part 2147483647/2147483647; all parts required) ".Length;
        var chunks = new List<string>(); var current = "";
        foreach (var entry in details.Split(", ", StringSplitOptions.None))
        {
            if (entry.Length > capacity) throw new InvalidDataException("Alarm part exceeds the host send limit.");
            if (current.Length > 0 && current.Length + 2 + entry.Length > capacity)
            {
                chunks.Add(current); current = "";
            }
            current = current.Length == 0 ? entry : current + ", " + entry;
        }
        chunks.Add(current);
        var messages = chunks.Select((chunk, i) =>
            $"{prefix}(part {i + 1}/{chunks.Count}; all parts required) {chunk}{suffix}").ToArray();
        if (messages.Any(part => part.Length > MaxText))
            throw new InvalidDataException("Alarm part exceeds the host send limit.");
        return messages;
    }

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
            var messages = Messages(snapshot);
            if (messages.Length > MaxParts)
            {
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    Hold = true,
                    Reason = "HOLD: alarm exceeds six-part sender capacity per holder; no warning claimed or send attempted.",
                    Notifications = notifications
                }));
                return 2;
            }
            var decision = new MergeStallAlarm(store ?? new FileAlarmStateStore(options["--state"]), clock ?? TimeProvider.System)
                .Evaluate(snapshot.Repository, snapshot.MergeReady, snapshot.LastMergeAt);
            if (decision.Warn)
            {
                foreach (var (role, session) in new[] { ("Quality", quality), ("Chief", chief) })
                    for (var part = 0; part < messages.Length; part++)
                    {
                        var exit = send(["send", "--session-id", session, "--text", messages[part]]);
                        notifications.Add(new(role, part + 1, messages.Length,
                            exit switch { 0 => "delivered", 6 => "queued", 1 => "refused", _ => "unconfirmed" }));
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
