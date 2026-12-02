using System.Text.Json;

namespace AgentBridge.Quality;

static class AppSelfTestCauseCommand
{
    const string Usage = """
          app-self-test-cause --evidence FILE
              Judges installed app self-test evidence offline, without rerunning the app.
              Exits 0 for a pass or captured cause, 1 for an evidence gap, 2 for invalid input.
        """;
    const string Missing = "Diagnostic capture did not produce evidence; this is not behavioral RED.";
    const string Gap = "ASSERTION FAILED: the failed installed self-test lacks app stderr, actual exit code, or app-process event-log cause; inspect app-exit-cause.json and app.stderr.log. Capture failures are evidence gaps, not a diagnosed cause.";
    const string Crash = "The failed installed self-test has stderr, exit code and app-process event evidence; cause still requires review.";
    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    sealed record Evidence(int? ExitCode, int ProcessId, string? Stderr, Event[] Events,
        string[] CaptureErrors, string[]? FailedChecks);
    sealed record Event(int ProcessId, string? Message);

    [QualityCommand("app-self-test-cause", Usage)]
    internal static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        if (args.Count != 2 || args[0] != "--evidence" || string.IsNullOrWhiteSpace(args[1]))
        {
            output.WriteLine(Usage);
            return 2;
        }
        if (!File.Exists(args[1]))
        {
            output.WriteLine(Missing);
            return 2;
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(args[1]));
            var observed = document.RootElement;
            if (!observed.GetProperty("failed").GetBoolean())
            {
                output.WriteLine("The installed self-test passed; no failing-app RED was observed.");
                return 0;
            }
            // These fields are mandatory even when null; absent capture data is not a cause.
            foreach (var name in new[] { "exitCode", "processId", "stderr", "events", "captureErrors" })
                _ = observed.GetProperty(name);
            var evidence = observed.Deserialize<Evidence>(Json)!;
            var crash = evidence.ExitCode is not null && !string.IsNullOrWhiteSpace(evidence.Stderr)
                && evidence.Events is not null && evidence.Events.Any(e =>
                    e is not null && e.ProcessId == evidence.ProcessId && !string.IsNullOrWhiteSpace(e.Message));
            var checks = evidence.ExitCode == 1 && evidence.FailedChecks is { Length: > 0 };
            if (!(crash || checks) || evidence.CaptureErrors is not { Length: 0 })
            {
                output.WriteLine(Gap);
                return 1;
            }
            output.WriteLine(checks && !crash
                ? $"The installed self-test exited normally with {evidence.FailedChecks!.Length} failed check(s): {string.Join(" | ", evidence.FailedChecks)}; cause still requires review."
                : Crash);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException or NotSupportedException)
        {
            output.WriteLine("app-self-test-cause: invalid or unreadable evidence; this is not behavioral RED.");
            return 2;
        }
    }
}
