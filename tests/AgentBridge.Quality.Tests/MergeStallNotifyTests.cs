using System.Text.Json;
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
    sealed class Store : IAlarmStateStore
    {
        public AlarmWindow? Window;
        public bool Fail;
        public T Update<T>(string key, Func<AlarmWindow?, (AlarmWindow? State, T Result)> change)
        {
            Assert.Equal("example/repo/merge-stall", key);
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
}
