using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class MergeStallAlarmTests
{
    static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-05T12:00:00Z");
    const string Repo = "example/repo";
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    sealed class Store : IAlarmStateStore
    {
        public readonly Dictionary<string, AlarmWindow> Windows = [];
        public bool Fail;
        public T Update<T>(string key, Func<AlarmWindow?, (AlarmWindow? State, T Result)> change)
        {
            var next = change(Windows.GetValueOrDefault(key));
            if (Fail) throw new IOException("store unavailable");
            if (next.State is not null) Windows[key] = next.State;
            return next.Result;
        }
    }
    sealed class Scratch : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"stall-{Guid.NewGuid():N}");
        public string State => Path.Combine(Root, "state.json");
        public Scratch() => Directory.CreateDirectory(Root);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    [Theory]
    [InlineData(59, true, false)]
    [InlineData(60, true, true)]
    [InlineData(61, false, false)]
    public void Warns_only_after_an_hour_without_merges_when_a_PR_is_ready(int minutes, bool ready, bool warn)
    {
        var clock = new Clock(); var store = new Store();
        Assert.False(new MergeStallAlarm(store, clock).Evaluate(Repo, false, Start).Warn);
        clock.Now = Start.AddMinutes(minutes);
        Assert.Equal(warn, new MergeStallAlarm(store, clock).Evaluate(Repo, ready, null).Warn);
    }

    [Fact]
    public void One_shot_runs_keep_the_first_observation_and_warning_window_without_a_known_merge()
    {
        var clock = new Clock(); var store = new Store();
        Assert.False(new MergeStallAlarm(store, clock).Evaluate(Repo, true, null).Warn);
        clock.Now = Start.AddMinutes(60);
        Assert.True(new MergeStallAlarm(store, clock).Evaluate(Repo, true, null).Warn);
        clock.Now = Start.AddMinutes(119);
        Assert.False(new MergeStallAlarm(store, clock).Evaluate(Repo, true, null).Warn);
        clock.Now = Start.AddMinutes(120);
        Assert.True(new MergeStallAlarm(store, clock).Evaluate(Repo, true, null).Warn);
        Assert.Null(store.Windows.Values.Single().LastMergeAt);
    }

    [Fact]
    public void Records_merges_even_without_ready_PRs_and_ignores_older_snapshots()
    {
        var clock = new Clock(); var store = new Store(); var alarm = new MergeStallAlarm(store, clock);
        alarm.Evaluate(Repo, true, Start.AddHours(-2));
        clock.Now = Start.AddMinutes(10);
        Assert.False(alarm.Evaluate(Repo, false, clock.Now).Warn);
        clock.Now = Start.AddMinutes(69);
        Assert.False(alarm.Evaluate(Repo, true, Start).Warn);
        clock.Now = Start.AddMinutes(70);
        var result = alarm.Evaluate(Repo, true, Start);
        Assert.True(result.Warn);
        Assert.Equal(Start.AddMinutes(10), result.State.LastMergeAt);
        Assert.Equal(clock.Now, result.State.LastWarningAt);
    }

    [Fact]
    public void A_clock_rollback_does_not_reset_or_duplicate_a_warning()
    {
        var clock = new Clock(); var store = new Store(); var alarm = new MergeStallAlarm(store, clock);
        Assert.True(alarm.Evaluate(Repo, true, Start.AddHours(-2)).Warn);
        clock.Now = Start.AddMinutes(-5);
        Assert.False(alarm.Evaluate(Repo, true, null).Warn);
        clock.Now = Start.AddMinutes(59);
        Assert.False(alarm.Evaluate(Repo, true, null).Warn);
        Assert.Throws<ArgumentException>(() => alarm.Evaluate(Repo, true, clock.Now.AddSeconds(1)));
    }

    [Fact]
    public void Rollback_before_the_first_warning_preserves_real_warning_time_on_disk()
    {
        using var files = new Scratch(); var clock = new Clock();
        new MergeStallAlarm(new FileAlarmStateStore(files.State), clock).Evaluate(Repo, false, Start.AddHours(-2));
        clock.Now = Start.AddMinutes(-5);
        var result = new MergeStallAlarm(new FileAlarmStateStore(files.State), clock).Evaluate(Repo, true, null);
        Assert.True(result.Warn);
        Assert.Equal(clock.Now, result.State.LastWarningAt);
        clock.Now = Start.AddMinutes(54);
        Assert.False(new MergeStallAlarm(new FileAlarmStateStore(files.State), clock).Evaluate(Repo, true, null).Warn);
        clock.Now = Start.AddMinutes(55);
        Assert.True(new MergeStallAlarm(new FileAlarmStateStore(files.State), clock).Evaluate(Repo, true, null).Warn);
    }

    [Fact]
    public void A_failed_save_never_returns_a_warning_claim()
    {
        var store = new Store { Fail = true };
        Assert.Throws<IOException>(() => new MergeStallAlarm(store, new Clock()).Evaluate(Repo, true, Start.AddHours(-2)));
        Assert.Empty(store.Windows);
    }

    [Fact]
    public void Disk_state_survives_restart_and_preserves_other_repo_and_per_head_windows()
    {
        using var files = new Scratch(); var clock = new Clock();
        var store = new FileAlarmStateStore(files.State);
        var headKey = "example/repo/threads/42@" + new string('a', 40);
        store.Update(headKey, _ => (new AlarmWindow(Start), true));
        new MergeStallAlarm(store, clock).Evaluate("other/repo", false, Start);
        Assert.True(new MergeStallAlarm(store, clock).Evaluate(Repo, true, Start.AddHours(-2)).Warn);
        clock.Now = Start.AddMinutes(59);
        var restarted = new FileAlarmStateStore(files.State);
        var result = new MergeStallAlarm(restarted, clock).Evaluate(Repo, true, null);
        Assert.False(result.Warn);
        Assert.Equal(Start.AddHours(-2), result.State.LastMergeAt);
        Assert.Equal(Start, result.State.LastWarningAt);
        Assert.Equal(Start, restarted.Update(headKey, old => (old!, old!.FirstSeenAt)));
        Assert.False(new MergeStallAlarm(restarted, clock).Evaluate("other/repo", true, null).Warn);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{\"Version\":2,\"Windows\":{}}")]
    [InlineData("{\"Version\":1,\"Windows\":{\"bad\":null}}")]
    [InlineData("{\"Version\":1,\"Windows\":{\"bad\":{}}}")]
    [InlineData("{\"Version\":1,\"Windows\":{\"bad\":{\"FirstSeenAt\":\"2026-12-05T12:00:00Z\",\"LastMergeAt\":null}}}")]
    [InlineData("{\"Version\":1,\"Windows\":{\"bad\":{\"FirstSeenAt\":\"2026-12-05T12:00:00Z\",\"LastWarningAt\":null}}}")]
    public void Invalid_disk_state_is_refused_without_overwriting_it(string json)
    {
        using var files = new Scratch(); File.WriteAllText(files.State, json);
        Assert.Throws<InvalidDataException>(() => new MergeStallAlarm(new FileAlarmStateStore(files.State), new Clock())
            .Evaluate(Repo, true, Start.AddHours(-2)));
        Assert.Equal(json, File.ReadAllText(files.State));
    }

    [Fact]
    public void A_busy_store_is_refused_without_changing_the_previous_state()
    {
        using var files = new Scratch(); var store = new FileAlarmStateStore(files.State);
        new MergeStallAlarm(store, new Clock()).Evaluate(Repo, false, Start);
        var before = File.ReadAllText(files.State);
        using var lease = new FileStream(files.State + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => new MergeStallAlarm(store, new Clock()).Evaluate(Repo, true, Start.AddHours(-2)));
        Assert.Equal(before, File.ReadAllText(files.State));
    }

    [Fact]
    public void A_failed_atomic_replace_propagates_and_removes_only_its_temporary_file()
    {
        using var files = new Scratch(); var store = new FileAlarmStateStore(files.State);
        var failure = Record.Exception(() => store.Update("test", _ =>
        {
            Directory.CreateDirectory(files.State);
            return (new AlarmWindow(Start, LastWarningAt: Start), true);
        }));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Empty(Directory.GetFiles(files.Root, "*.tmp"));
        Assert.True(Directory.Exists(files.State));
    }

    [Fact]
    public void A_warning_is_claimed_only_after_the_replacement_is_durably_committed()
    {
        using var files = new Scratch(); var targets = new List<string>(); var commitFails = false;
        var store = new FileAlarmStateStore(files.State, (temporary, target) =>
        {
            Assert.Equal(files.Root, Path.GetDirectoryName(temporary));
            targets.Add(target);
            File.Move(temporary, target, overwrite: true);
            if (commitFails) throw new IOException("directory commit failed");
        });
        Assert.True(new MergeStallAlarm(store, new Clock()).Evaluate(Repo, true, Start.AddHours(-2)).Warn);
        Assert.Equal([Path.GetFullPath(files.State)], targets);
        commitFails = true;
        var later = new Clock { Now = Start.AddHours(2) };
        Assert.Throws<IOException>(() => new MergeStallAlarm(store, later).Evaluate(Repo, true, null));
        Assert.Equal(2, targets.Count);
        Assert.Empty(Directory.GetFiles(files.Root, "*.tmp"));
    }

    [Fact]
    public void State_directory_links_are_committed_before_every_warning_claim()
    {
        using var files = new Scratch(); var committed = new List<string>();
        var nested = Path.GetFullPath(Path.Combine(files.Root, "new", "deeper"));
        var store = new FileAlarmStateStore(Path.Combine(nested, "state.json"),
            (temporary, target) => File.Move(temporary, target, overwrite: true), committed.Add);
        string[] links = [Path.GetDirectoryName(nested)!, Path.GetFullPath(files.Root)];
        Assert.True(new MergeStallAlarm(store, new Clock()).Evaluate(Repo, true, Start.AddHours(-2)).Warn);
        Assert.Equal(links, committed.Take(2));
        committed.Clear(); // Already-existing directories may still be uncommitted from a failed run.
        Assert.True(new MergeStallAlarm(store, new Clock { Now = Start.AddHours(2) }).Evaluate(Repo, true, null).Warn);
        Assert.Equal(links, committed.Take(2));
    }

    [Fact]
    public void Native_command_consumes_an_explicit_snapshot_without_GitHub_or_host_actions()
    {
        using var files = new Scratch(); var clock = new Clock();
        var snapshot = Path.Combine(files.Root, "snapshot.json");
        File.WriteAllText(snapshot, JsonSerializer.Serialize(new { Repository = Repo, MergeReady = true, LastMergeAt = Start.AddHours(-2) }));
        string[] args = ["--state", files.State, "--snapshot", snapshot];
        using var output = new StringWriter();
        Assert.Equal(0, MergeStallCommand.Run(args, output, clock));
        using var decision = JsonDocument.Parse(output.ToString());
        Assert.True(decision.RootElement.GetProperty("Warn").GetBoolean());
        using var again = new StringWriter();
        Assert.Equal(0, MergeStallCommand.Run(args, again, clock));
        Assert.Contains("\"Warn\":false", again.ToString(), StringComparison.Ordinal);
        File.WriteAllText(snapshot, "{\"Repository\":\"example/repo\",\"LastMergeAt\":null}");
        using var refused = new StringWriter();
        Assert.Equal(2, MergeStallCommand.Run(args, refused, clock));
        Assert.Contains("HOLD", refused.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"Repository\":null,\"MergeReady\":true,\"LastMergeAt\":null}")]
    [InlineData("{\"Repository\":\"invalid\",\"MergeReady\":true,\"LastMergeAt\":null}")]
    [InlineData("{\"Repository\":\"example/repo\",\"MergeReady\":true}")]
    [InlineData("{\"Repository\":\"example/repo\",\"MergeReady\":\"true\",\"LastMergeAt\":null}")]
    [InlineData("{\"Repository\":\"example/repo\",\"MergeReady\":true,\"LastMergeAt\":\"0001-01-01T00:00:00Z\"}")]
    public void Unknown_or_invalid_snapshot_is_HOLD_and_does_not_create_state(string json)
    {
        using var files = new Scratch(); var snapshot = Path.Combine(files.Root, "snapshot.json");
        File.WriteAllText(snapshot, json);
        using var output = new StringWriter();
        Assert.Equal(2, MergeStallCommand.Run(["--snapshot", snapshot, "--state", files.State], output, new Clock()));
        Assert.Contains("HOLD", output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(files.State));
    }
}
