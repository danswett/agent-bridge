using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class MergeStallNotifyTests
{
    static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-05T12:00:00Z");
    const string Quality = "11111111-1111-4111-8111-111111111111";
    const string Chief = "22222222-2222-4222-8222-222222222222";
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    sealed class Store(string repository = "example/repo") : IAlarmStateStore
    {
        public AlarmWindow? Window;
        public bool Fail;
        public T Update<T>(string key, Func<AlarmWindow?, (AlarmWindow? State, T Result)> change)
        {
            Assert.Equal(repository + "/merge-stall", key);
            if (Fail) throw new IOException("unavailable");
            var next = change(Window);
            if (next.State is not null) Window = next.State;
            return next.Result;
        }
    }
    sealed class Files : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), $"stall-notify-{Guid.NewGuid():N}");
        public string Snapshot => Path.Combine(root, "snapshot.json");
        public string State => Path.Combine(root, "state.json");
        public string[] Args => ["--snapshot", Snapshot, "--state", State, "--quality-session", Quality, "--chief-session", Chief];
        public Files() { Directory.CreateDirectory(root); Write(true, Start.AddHours(-2)); }
        public void Write(bool ready, DateTimeOffset? merge) => File.WriteAllText(Snapshot,
            JsonSerializer.Serialize(new { Repository = "example/repo", MergeReady = ready, LastMergeAt = merge }));
        public void Dispose() => Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void Commits_the_warning_before_notifying_only_the_explicit_holders()
    {
        using var files = new Files(); var store = new Store(); var calls = new List<string[]>();
        using var output = new StringWriter();
        Assert.Equal(0, MergeStallNotifyCommand.Run(files.Args, output, args =>
        {
            Assert.Equal(Start, store.Window!.LastWarningAt);
            calls.Add(args.ToArray());
            return calls.Count == 1 ? 6 : 0;
        }, new Clock(), store));
        Assert.Equal(2, calls.Count);
        Assert.Equal(["send", "--session-id", Quality, "--text"], calls[0][..4]);
        Assert.Equal(["send", "--session-id", Chief, "--text"], calls[1][..4]);
        Assert.Equal(5, calls[0].Length);
        Assert.Equal(calls[0][4], calls[1][4]);
        Assert.Contains("https://github.com/example/repo/pulls", calls[0][4], StringComparison.Ordinal);
        Assert.Contains("60 minutes", calls[0][4], StringComparison.Ordinal);
        Assert.Contains("details unavailable (legacy snapshot)", calls[0][4], StringComparison.Ordinal);
        Assert.Contains("queued", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("delivered", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Restarted_one_shots_keep_the_disk_warning_window_and_merge_watermark()
    {
        using var files = new Files(); var clock = new Clock(); var sends = 0;
        int Run()
        {
            using var output = new StringWriter();
            return MergeStallNotifyCommand.Run(files.Args, output, _ => { sends++; return 0; }, clock);
        }
        files.Write(true, null);
        Assert.Equal(0, Run()); Assert.Equal(0, sends);
        clock.Now = Start.AddMinutes(60);
        Assert.Equal(0, Run()); Assert.Equal(2, sends);
        clock.Now = Start.AddMinutes(119);
        Assert.Equal(0, Run()); Assert.Equal(2, sends);
        files.Write(false, clock.Now);
        Assert.Equal(0, Run()); Assert.Equal(2, sends);
        files.Write(true, Start);
        clock.Now = Start.AddMinutes(178);
        Assert.Equal(0, Run()); Assert.Equal(2, sends);
        clock.Now = Start.AddMinutes(179);
        Assert.Equal(0, Run()); Assert.Equal(4, sends);
    }

    [Theory]
    [InlineData("--quality-session", "SG Quality Lead")]
    [InlineData("--chief-session", "agent_bridge_1234567890abcdef")]
    [InlineData("--quality-session", "00000000-0000-0000-0000-000000000000")]
    [InlineData("--chief-session", "")]
    [InlineData("--chief-session", Quality)]
    public void Invalid_holder_input_cannot_consume_a_warning(string flag, string value)
    {
        using var files = new Files(); var args = files.Args; var store = new Store();
        args[Array.IndexOf(args, flag) + 1] = value;
        using var output = new StringWriter();
        Assert.Equal(2, MergeStallNotifyCommand.Run(args, output, _ => throw new Exception("must not send"), new Clock(), store));
        Assert.Null(store.Window);
        Assert.Contains("HOLD", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--unexpected", "value")]
    [InlineData("--quality-session", Quality)]
    [InlineData("--state")]
    public void Invalid_options_cannot_consume_a_warning(params string[] extra)
    {
        using var files = new Files(); var store = new Store(); using var output = new StringWriter();
        Assert.Equal(2, MergeStallNotifyCommand.Run([.. files.Args, .. extra], output,
            _ => throw new Exception("must not send"), new Clock(), store));
        Assert.Null(store.Window);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Repository\":\"bad/repo/path\",\"MergeReady\":true,\"LastMergeAt\":null}")]
    [InlineData("null")]
    public void Invalid_snapshot_cannot_consume_a_warning(string snapshot)
    {
        using var files = new Files(); var store = new Store(); using var output = new StringWriter();
        File.WriteAllText(files.Snapshot, snapshot);
        Assert.Equal(2, MergeStallNotifyCommand.Run(files.Args, output,
            _ => throw new Exception("must not send"), new Clock(), store));
        Assert.Null(store.Window);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(9)]
    public void Refused_uncertain_or_unknown_send_stops_without_retry_or_fallback(int exit)
    {
        using var files = new Files(); var store = new Store(); var calls = 0;
        using var output = new StringWriter();
        Assert.Equal(2, MergeStallNotifyCommand.Run(files.Args, output, _ => { calls++; return exit; }, new Clock(), store));
        Assert.Equal(1, calls);
        Assert.Equal(Start, store.Window!.LastWarningAt);
        Assert.Contains("HOLD", output.ToString(), StringComparison.Ordinal);
        using var again = new StringWriter();
        Assert.Equal(0, MergeStallNotifyCommand.Run(files.Args, again, _ => throw new Exception("must not resend"), new Clock(), store));
    }

    [Fact]
    public void A_store_failure_never_sends_and_a_transport_exception_is_not_retried()
    {
        using var files = new Files(); var store = new Store { Fail = true };
        using var output = new StringWriter();
        Assert.Equal(2, MergeStallNotifyCommand.Run(files.Args, output, _ => throw new Exception("must not send"), new Clock(), store));
        Assert.Null(store.Window);
        store.Fail = false;
        Assert.Equal(2, MergeStallNotifyCommand.Run(files.Args, output, _ => throw new IOException("transport unavailable"), new Clock(), store));
        Assert.Equal(Start, store.Window!.LastWarningAt);
        Assert.Contains("HOLD", output.ToString(), StringComparison.Ordinal);
    }

    static object Pr(int number, char head = 'a', int threads = 0, string[]? missing = null,
        bool red = false, bool conflicts = false, bool held = false, bool ready = false, bool armed = false) =>
        new
        {
            Number = number,
            Head = new string(head, 40),
            UnresolvedThreads = threads,
            MissingFamilies = missing ?? [],
            CiRed = red,
            Conflicts = conflicts,
            Held = held,
            MergeReady = ready,
            Armed = armed
        };

    static void WritePrs(Files files, bool ready, params object[] prs) => File.WriteAllText(files.Snapshot,
        JsonSerializer.Serialize(new { Repository = "example/repo", MergeReady = ready, LastMergeAt = Start.AddHours(-2), PullRequests = prs }));

    [Theory]
    [InlineData(79, 0, 1)]
    [InlineData(79, 43, 1)]
    [InlineData(79, 44, 2)]
    [InlineData(80, 0, 2)]
    [InlineData(450, 0, 6)]
    public void Transport_boundary_preserves_every_exact_head_in_order_for_both_holders(int count, int padding, int parts)
    {
        using var files = new Files(); var calls = new List<string[]>();
        WritePrs(files, true, Enumerable.Range(1000, count).Reverse().Select(n => Pr(n, ready: true)).ToArray());
        var snapshot = JsonNode.Parse(File.ReadAllText(files.Snapshot))!;
        var repository = "example/repo" + new string('x', padding);
        snapshot["Repository"] = repository; File.WriteAllText(files.Snapshot, snapshot.ToJsonString());
        var store = new Store(repository); using var output = new StringWriter();
        Assert.Equal(0, MergeStallNotifyCommand.Run(files.Args, output, args =>
        {
            Assert.Equal(Start, store.Window!.LastWarningAt);
            calls.Add(args.ToArray());
            return args[4].Length > 4096 ? 1 : calls.Count % 2 == 1 ? 6 : 0;
        }, new Clock(), store));
        Assert.Equal(parts * 2, calls.Count);
        foreach (var holder in new[] { Quality, Chief })
        {
            var messages = calls.Where(c => c[2] == holder).Select(c => c[4]).ToArray();
            Assert.Equal(parts, messages.Length);
            Assert.All(messages, m => Assert.InRange(m.Length, 1, 4096));
            Assert.All(messages, m => Assert.Contains("not merge authority", m, StringComparison.Ordinal));
            Assert.Contains("threads=0; missing receipt family=0; CI red=0; conflicts=0; hold=0", messages[0], StringComparison.Ordinal);
            Assert.Equal(Enumerable.Range(1000, count).Select(n => $"{n}@{new string('a', 40)}"),
                messages.SelectMany(m => Regex.Matches(m, @"\b\d+@[a-f0-9]{40}\b").Select(match => match.Value)));
            if (parts > 1)
                for (var i = 0; i < parts; i++) Assert.Contains($"part {i + 1}/{parts}", messages[i], StringComparison.Ordinal);
        }
        Assert.Equal(calls.Take(parts).Select(c => c[4]), calls.Skip(parts).Select(c => c[4]));
        if (padding == 43) Assert.Equal(4096, calls[0][4].Length);
    }

    [Fact]
    public void A_seven_part_batch_is_capacity_HOLD_without_claiming_or_attempting_a_send()
    {
        using var files = new Files(); var store = new Store(); var attempts = new Dictionary<string, int>();
        var previous = new AlarmWindow(Start.AddHours(-3), Start.AddHours(-2), Start.AddHours(-2));
        store.Window = previous;
        WritePrs(files, true, Enumerable.Range(1000, 500).Select(n => Pr(n, ready: true)).ToArray());
        int RateLimitedSend(IReadOnlyList<string> args)
        {
            attempts[args[2]] = attempts.GetValueOrDefault(args[2]) + 1;
            return attempts[args[2]] <= 6 ? 6 : 1;
        }
        using var output = new StringWriter();
        Assert.Equal(2, MergeStallNotifyCommand.Run(files.Args, output, RateLimitedSend, new Clock(), store));
        Assert.Same(previous, store.Window);
        Assert.Empty(attempts);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.True(result.RootElement.GetProperty("Hold").GetBoolean());
        Assert.Contains("capacity", result.RootElement.GetProperty("Reason").GetString()!, StringComparison.Ordinal);
        Assert.Equal(0, result.RootElement.GetProperty("Notifications").GetArrayLength());
        WritePrs(files, true, Pr(1, ready: true));
        Assert.Equal(0, MergeStallNotifyCommand.Run(files.Args, new StringWriter(), RateLimitedSend, new Clock(), store));
        Assert.Equal(Start, store.Window!.LastWarningAt);
        Assert.Equal(2, attempts.Count);
    }

    [Fact]
    public void An_unsplittable_payload_is_HOLD_before_consuming_the_warning()
    {
        using var files = new Files(); var repository = new string('x', 4096) + "/repo";
        File.WriteAllText(files.Snapshot, JsonSerializer.Serialize(new { Repository = repository, MergeReady = true, LastMergeAt = Start.AddHours(-2) }));
        var store = new Store(repository); using var output = new StringWriter();
        Assert.Equal(2, MergeStallNotifyCommand.Run(files.Args, output, _ => 1, new Clock(), store));
        Assert.Null(store.Window);
        Assert.Contains("HOLD", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Partial_batches_stop_at_the_failed_part_and_retain_the_claim_without_resending(int failedCall)
    {
        using var files = new Files(); var store = new Store(); var calls = 0;
        WritePrs(files, true, Enumerable.Range(1000, 80).Select(n => Pr(n, ready: true)).ToArray());
        using var output = new StringWriter();
        Assert.Equal(2, MergeStallNotifyCommand.Run(files.Args, output, _ => ++calls == failedCall ? 1 : 0, new Clock(), store));
        Assert.Equal(failedCall, calls);
        Assert.Equal(Start, store.Window!.LastWarningAt);
        using var result = JsonDocument.Parse(output.ToString());
        var notifications = result.RootElement.GetProperty("Notifications");
        Assert.Equal(failedCall, notifications.GetArrayLength());
        Assert.Equal(failedCall == 2 ? 2 : 1, notifications[failedCall - 1].GetProperty("Part").GetInt32());
        Assert.Equal(2, notifications[failedCall - 1].GetProperty("Parts").GetInt32());
        Assert.Equal("refused", notifications[failedCall - 1].GetProperty("Outcome").GetString());
        Assert.Equal(0, MergeStallNotifyCommand.Run(files.Args, new StringWriter(),
            _ => throw new Exception("must not resend"), new Clock(), store));
    }

    [Fact]
    public void Alarm_names_overlapping_blocker_PR_counts_and_only_ready_unarmed_exact_heads()
    {
        using var files = new Files(); var calls = new List<string>();
        WritePrs(files, true, Pr(20, 'b', ready: true), Pr(10, ready: true),
            Pr(30, 'c', ready: true, armed: true), Pr(40, threads: 3, missing: ["gpt", "sonnet"], red: true, conflicts: true, held: true),
            Pr(50, threads: 1, missing: ["gpt"], red: true, conflicts: true, held: true),
            Pr(60, missing: ["sonnet"], red: true, conflicts: true, held: true),
            Pr(70, red: true, conflicts: true, held: true), Pr(80, conflicts: true, held: true), Pr(90, held: true), Pr(100));
        using var output = new StringWriter();
        Assert.Equal(0, MergeStallNotifyCommand.Run(files.Args, output, args => { calls.Add(args[4]); return 0; }, new Clock(), new Store()));
        Assert.Equal(2, calls.Count);
        Assert.Equal(calls[0], calls[1]);
        Assert.Contains("threads=2; missing receipt family=3; CI red=4; conflicts=5; hold=6", calls[0], StringComparison.Ordinal);
        var identities = $"10@{new string('a', 40)}, 20@{new string('b', 40)}";
        Assert.Contains($"Merge-ready-but-unarmed: {identities}.", calls[0], StringComparison.Ordinal);
        Assert.DoesNotContain("30@", calls[0], StringComparison.Ordinal);
        Assert.DoesNotContain("100@", calls[0], StringComparison.Ordinal);
        using var offline = new StringWriter();
        Assert.Equal(0, MergeStallCommand.Run(["--snapshot", files.Snapshot, "--state", files.State], offline, new Clock()));
        using var decision = JsonDocument.Parse(offline.ToString());
        Assert.Contains(identities, decision.RootElement.GetProperty("Details").GetString()!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void No_ready_unarmed_PRs_are_reported_as_none_without_inventing_candidates(bool empty)
    {
        using var files = new Files();
        WritePrs(files, false, empty ? [] : [Pr(1, threads: 2), Pr(2, missing: ["gpt", "sonnet"])]);
        using var output = new StringWriter();
        Assert.Equal(0, MergeStallCommand.Run(["--snapshot", files.Snapshot, "--state", files.State], output, new Clock()));
        using var decision = JsonDocument.Parse(output.ToString());
        Assert.False(decision.RootElement.GetProperty("Warn").GetBoolean());
        var details = decision.RootElement.GetProperty("Details").GetString()!;
        Assert.Contains($"threads={(empty ? 0 : 1)}; missing receipt family={(empty ? 0 : 1)}; CI red=0; conflicts=0; hold=0",
            details, StringComparison.Ordinal);
        Assert.Contains("Merge-ready-but-unarmed: none.", details, StringComparison.Ordinal);
        Assert.Equal(0, MergeStallNotifyCommand.Run(files.Args, new StringWriter(),
            _ => throw new Exception("must not send"), new Clock(), new Store()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Legacy_collector_metadata_and_explicit_null_details_preserve_the_alarm(bool explicitNull)
    {
        using var files = new Files();
        var snapshot = JsonNode.Parse(File.ReadAllText(files.Snapshot))!;
        snapshot["CollectedAt"] = Start.ToString("O");
        if (explicitNull) snapshot["PullRequests"] = null;
        File.WriteAllText(files.Snapshot, snapshot.ToJsonString());
        using var output = new StringWriter(); var calls = 0;
        Assert.Equal(0, MergeStallNotifyCommand.Run(files.Args, output, args =>
        {
            calls++;
            Assert.Contains("details unavailable (legacy snapshot)", args[4], StringComparison.Ordinal);
            return 0;
        }, new Clock(), new Store()));
        Assert.Equal(2, calls);
        using var offline = new StringWriter();
        Assert.Equal(0, MergeStallCommand.Run(["--snapshot", files.Snapshot, "--state", files.State], offline, new Clock()));
        Assert.Contains("\"Warn\":true", offline.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Already_armed_ready_work_still_warns_without_being_listed_as_unarmed()
    {
        using var files = new Files(); WritePrs(files, true, Pr(1, ready: true, armed: true));
        using var output = new StringWriter(); var calls = 0;
        Assert.Equal(0, MergeStallNotifyCommand.Run(files.Args, output, args =>
        {
            calls++;
            Assert.Contains("Merge-ready-but-unarmed: none.", args[4], StringComparison.Ordinal);
            return 0;
        }, new Clock(), new Store()));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("short-head")]
    [InlineData("uppercase-head")]
    [InlineData("number")]
    [InlineData("threads")]
    [InlineData("families")]
    [InlineData("family-name")]
    [InlineData("family-null")]
    [InlineData("null-pr")]
    [InlineData("duplicate-pr")]
    [InlineData("missing-field")]
    [InlineData("inconsistent-ready")]
    [InlineData("blocked-ready")]
    [InlineData("duplicate-property")]
    [InlineData("unknown-pr-field")]
    public void Invalid_PR_details_are_HOLD_before_either_command_consumes_the_warning(string invalid)
    {
        using var files = new Files(); WritePrs(files, true, Pr(1, ready: true));
        var snapshot = JsonNode.Parse(File.ReadAllText(files.Snapshot))!;
        var prs = snapshot["PullRequests"]!.AsArray(); var pr = prs[0]!.AsObject();
        switch (invalid)
        {
            case "head": pr["Head"] = "not-a-head"; break;
            case "short-head": pr["Head"] = new string('a', 39); break;
            case "uppercase-head": pr["Head"] = new string('A', 40); break;
            case "number": pr["Number"] = 0; break;
            case "threads": pr["UnresolvedThreads"] = -1; break;
            case "families": pr["MissingFamilies"] = null; break;
            case "family-name": pr["MissingFamilies"] = new JsonArray(""); break;
            case "family-null": pr["MissingFamilies"] = new JsonArray((JsonNode?)null); break;
            case "null-pr": prs[0] = null; break;
            case "duplicate-pr": prs.Add(pr.DeepClone()); break;
            case "missing-field": pr.Remove("Armed"); break;
            case "inconsistent-ready": snapshot["MergeReady"] = false; break;
            case "blocked-ready": pr["Held"] = true; break;
            case "unknown-pr-field": pr["Extra"] = true; break;
        }
        var json = snapshot.ToJsonString();
        if (invalid == "duplicate-property") json = json.Replace("\"Armed\":false", "\"Armed\":true,\"Armed\":false", StringComparison.Ordinal);
        File.WriteAllText(files.Snapshot, json);
        var store = new Store(); using var notify = new StringWriter(); using var offline = new StringWriter();
        Assert.Equal(2, MergeStallNotifyCommand.Run(files.Args, notify,
            _ => throw new Exception("must not send"), new Clock(), store));
        Assert.Null(store.Window);
        Assert.Contains("HOLD", notify.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, MergeStallCommand.Run(["--snapshot", files.Snapshot, "--state", files.State], offline, new Clock()));
        Assert.False(File.Exists(files.State));
        Assert.Contains("HOLD", offline.ToString(), StringComparison.Ordinal);
    }
}
