using System.Text.Json.Nodes;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The host's launch requests, keyed by the caller's request id (#2743): one slot per id, never a
// shared one that a second caller overwrites, and kept across a restart.
public sealed class LaunchRequestStoreTests : IDisposable
{
    readonly string _folder = Directory.CreateTempSubdirectory("ablaunchq").FullName;
    readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 20, 16, 0, 0, TimeSpan.Zero));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    string FilePath => Path.Combine(_folder, LaunchRequestStore.FileName);

    readonly List<string> _logged = [];

    LaunchRequestStore Open()
    {
        var (store, problem) = LaunchRequestStore.Open(_folder, _time, _logged.Add);
        Assert.Null(problem);
        return store!;
    }

    // #9062 B2c review: a launch is owned by the first process that claims it, by pid and exact start, across a restart;
    // a later process of the same session (a resume) never takes it over.
    [Fact]
    public void A_launched_request_is_owned_by_one_process_across_a_restart()
    {
        var store = Open();
        store.Enqueue("req-1", "prompt");
        var started = _time.GetUtcNow().AddSeconds(-5);
        Assert.False(store.OwnProcess("req-1", 10, started));
        store.Begin("req-1");
        Assert.False(store.OwnProcess("req-1", 10, started));
        store.Launched("req-1", "session-a");
        Assert.True(store.OwnProcess("req-1", 10, started));
        Assert.True(store.OwnProcess("req-1", 10, started));
        var reopened = Open();
        Assert.True(reopened.OwnProcess("req-1", 10, started));
        Assert.False(reopened.OwnProcess("req-1", 11, started.AddMinutes(1)));
        Assert.False(reopened.OwnProcess("req-1", 10, started.AddSeconds(1)));
        Assert.False(reopened.OwnProcess("missing", 10, started));
    }
    [Fact]
    public async Task A_watch_ignores_unrelated_changes_and_cancellation_does_not_change_the_record()
    {
        var store = Open();
        store.Enqueue("one", "prompt");
        using var stop = new CancellationTokenSource();
        var canceled = store.WatchAsync("one", _time.GetUtcNow().AddMinutes(1), stop.Token);
        var watched = store.WatchAsync("one", _time.GetUtcNow().AddMinutes(1));
        store.Enqueue("two", "other");
        Assert.False(watched.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal(LaunchRequestState.Queued, store.Get("one")!.State);
        store.Refuse("one", "fixture");
        await watched.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LaunchRequestState.Refused, store.Get("one")!.State);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("\"text\"")]
    public void A_non_object_request_is_damage_not_a_startup_exception(string value)
    {
        var damaged = "{\"version\":1,\"requests\":[" + value + "]}";
        File.WriteAllText(FilePath, damaged);
        var opened = LaunchRequestStore.Open(_folder, _time);
        Assert.Null(opened.Store);
        Assert.Contains("damaged", opened.Problem);
        Assert.Equal(damaged, File.ReadAllText(FilePath));
    }

    [Fact]
    public void The_same_id_twice_returns_one_record_and_is_not_queued_again()
    {
        var store = Open();
        var first = store.Enqueue("req-1", "start the build");
        Assert.True(store.Begin("req-1"));
        Assert.True(store.Launched("req-1", "session-a"));

        var again = store.Enqueue("req-1", "start the build");

        Assert.Equal(EnqueueStatus.Added, first.Status);
        Assert.Equal(EnqueueStatus.Existing, again.Status);
        Assert.Equal(LaunchRequestState.Launched, again.Record!.State);
        Assert.Equal("session-a", again.Record.Session);
        Assert.Single(store.All());
    }

    [Fact]
    public void Two_ids_do_not_overwrite_each_other()
    {
        var store = Open();
        store.Enqueue("req-1", "one");
        store.Enqueue("req-2", "two");
        store.Begin("req-2");
        store.Refuse("req-2", "busy");

        Assert.Equal(LaunchRequestState.Queued, store.Get("req-1")!.State);
        Assert.Equal(LaunchRequestState.Refused, store.Get("req-2")!.State);
        Assert.Equal("busy", store.Get("req-2")!.Code);
    }

    [Fact]
    public void A_state_never_moves_backward_or_skips_launching()
    {
        var store = Open();
        store.Enqueue("req-1", "one");
        Assert.False(store.Launched("req-1", "session-a"));
        Assert.True(store.Begin("req-1"));
        Assert.False(store.Begin("req-1"));
        Assert.True(store.Fail("req-1", "agent-exited"));
        Assert.False(store.Launched("req-1", "session-a"));
        Assert.False(store.Refuse("req-1", "busy"));
        Assert.False(store.Begin("unknown"));

        var record = store.Get("req-1")!;
        Assert.Equal(LaunchRequestState.Failed, record.State);
        Assert.Equal("agent-exited", record.Code);
    }

    [Fact]
    public void A_restart_keeps_finished_and_queued_records_without_the_launch_text()
    {
        var store = Open();
        store.Enqueue("req-1", "secret prompt text");
        store.Enqueue("req-2", "other");
        store.Begin("req-2");
        store.Launched("req-2", "session-b");

        var reopened = Open();

        Assert.Equal(LaunchRequestState.Queued, reopened.Get("req-1")!.State);
        Assert.Equal("session-b", reopened.Get("req-2")!.Session);
        Assert.Equal(EnqueueStatus.Existing, reopened.Enqueue("req-1", "secret prompt text").Status);
        Assert.DoesNotContain("secret prompt text", File.ReadAllText(FilePath));
    }

    [Fact]
    public void End_when_idle_survives_a_restart_in_every_state_and_ends_nothing()
    {
        var store = Open();
        foreach (var (id, end) in new[] { ("queued", (bool?)true), ("launching", true), ("launched", false), ("unset", null) })
        { store.Enqueue(id, id, new LaunchRequest { Request = id, EndWhenIdle = end }); }
        store.Begin("launching");
        store.Begin("launched");
        store.Launched("launched", "session-a");

        var reopened = Open();

        Assert.True(reopened.Get("queued")!.EndWhenIdle);
        Assert.Equal(LaunchRequestState.Queued, reopened.Get("queued")!.State);
        // A launch the restart interrupted keeps its policy for the later lifecycle handoff (S6), never relaunched.
        Assert.True(reopened.Get("launching")!.EndWhenIdle);
        Assert.Equal("restarted", reopened.Get("launching")!.Code);
        Assert.False(reopened.Get("launched")!.EndWhenIdle);
        Assert.Equal("session-a", reopened.Get("launched")!.Session);
        Assert.Null(reopened.Get("unset")!.EndWhenIdle);
    }

    [Fact]
    public void A_record_left_launching_fails_as_restarted_after_a_restart()
    {
        var store = Open();
        store.Enqueue("req-1", "one");
        store.Begin("req-1");

        var record = Open().Get("req-1")!;

        Assert.Equal(LaunchRequestState.Failed, record.State);
        Assert.Equal("restarted", record.Code);
    }

    // #9431: only a record a restart failed can be settled launched from its audited start, once, and it stays so across a reopen.
    [Fact]
    public void Only_a_restarted_record_is_recovered_as_launched()
    {
        var store = Open();
        foreach (var id in new[] { "restarted", "failed", "queued" }) { store.Enqueue(id, id); }
        store.Begin("restarted");
        store.Fail("failed", "failed");
        var reopened = Open();

        Assert.False(reopened.Recovered("failed", "session-a"));
        Assert.False(reopened.Recovered("queued", "session-a"));
        Assert.True(reopened.Recovered("restarted", "session-a"));
        Assert.False(reopened.Recovered("restarted", "session-b"));
        var settled = Open().Get("restarted")!;
        Assert.Equal((LaunchRequestState.Launched, "session-a", null), (settled.State, settled.Session, settled.Code));
    }

    [Theory]
    [InlineData(LaunchRequestState.Launched)]
    [InlineData(LaunchRequestState.Refused)]
    [InlineData(LaunchRequestState.Failed)]
    public void A_receipt_and_its_metadata_survive_restart_until_twenty_four_hours_after_completion(LaunchRequestState outcome)
    {
        var store = Open();
        var metadata = new AgentBridge.Protocol.LaunchRequest
        {
            Request = "done",
            Claim = "repo/issue",
            Assignment = new() { Project = "slipgates", Repository = "danswett/agent-bridge", WorkItems = [9062], Prs = [] },
            EndWhenIdle = true,
            DisplayRole = "builder",
            QueueDeadline = _time.GetUtcNow().AddMinutes(10),
            FollowingDeadline = _time.GetUtcNow().AddMinutes(20),
        };
        var queued = store.Enqueue("done", "one", metadata).Record!;
        store.Enqueue("waiting", "two");
        _time.Advance(TimeSpan.FromHours(2));
        Assert.True(store.Begin("done"));
        Assert.True(outcome switch
        {
            LaunchRequestState.Launched => store.Launched("done", "session-a"),
            LaunchRequestState.Refused => store.Refuse("done", "busy"),
            _ => store.Fail("done", "failed"),
        });
        var receipt = store.Get("done")!;
        Assert.Equal(outcome, receipt.State);
        Assert.Equal(queued.QueuedAt.AddHours(2), receipt.ChangedAt);
        Assert.Equal(metadata.Claim, receipt.Claim);
        Assert.Equal(metadata.Assignment, receipt.Assignment);
        Assert.Equal(metadata.EndWhenIdle, receipt.EndWhenIdle);
        Assert.Equal(metadata.DisplayRole, receipt.DisplayRole);
        Assert.Equal(metadata.QueueDeadline, receipt.QueueDeadline);
        Assert.Equal(metadata.FollowingDeadline, receipt.FollowingDeadline);

        _time.Advance(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(59));
        Assert.Equal(receipt, store.Get("done"));
        store = Open();
        Assert.Equal(receipt, store.Get("done"));
        Assert.Contains(receipt, store.All());
        Assert.Equal(new EnqueueResult(EnqueueStatus.Existing, receipt), store.Enqueue("done", "one", metadata));
        Assert.Contains("\"claim\"", File.ReadAllText(FilePath));

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(store.Get("done"));
        Assert.DoesNotContain(store.All(), r => r.Id == "done");
        store = Open();
        Assert.Null(store.Get("done"));
        Assert.DoesNotContain("\"claim\"", File.ReadAllText(FilePath));
        Assert.Equal(new EnqueueResult(EnqueueStatus.Used, null), store.Enqueue("done", "one", metadata));
        Assert.Equal(EnqueueStatus.Conflict, store.Enqueue("done", "changed").Status);
        Assert.False(store.Begin("done"));
        Assert.Equal(LaunchRequestState.Queued, store.Get("waiting")!.State);
    }

    [Fact]
    public void A_damaged_file_is_refused_with_a_reason_and_left_in_place()
    {
        File.WriteAllText(FilePath, "{\"version\":1,\"requests\":[{\"id\":");
        var before = File.ReadAllBytes(FilePath);

        var (store, problem) = LaunchRequestStore.Open(_folder, _time);

        Assert.Null(store);
        Assert.Contains(LaunchRequestStore.FileName, problem);
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    public static TheoryData<string, string> DamagedTimestamps()
    {
        var cases = new TheoryData<string, string>();
        foreach (var field in new[] { "queuedAt", "changedAt", "finishedAt" })
        {
            foreach (var timestamp in new[]
            {
                "2026-11-20", "2026-11-20T16:00", "2026-11-20T16:00Z",
                "2026-11-20T16:00:00", "2026-11-20T16:00:00.1234567",
                "2026-11-20T16:00:00.Z", "2026-11-20T16:00:00+00",
                "2026-02-30T16:00:00Z", "2026-11-20T16:00:00+15:00", "not-a-timestamp"
            })
            {
                cases.Add(field, timestamp);
            }
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(DamagedTimestamps))]
    public void A_damaged_timestamp_refuses_the_whole_store_and_preserves_its_exact_bytes(string field, string timestamp)
    {
        WriteTimestampFixture(
            field == "queuedAt" ? timestamp : "2026-11-20T00:00:00Z",
            field == "changedAt" ? timestamp : "2026-11-20T16:00:00Z",
            field == "finishedAt" ? timestamp : "2026-11-20T00:00:00Z");
        var before = File.ReadAllBytes(FilePath);

        var (store, problem) = LaunchRequestStore.Open(_folder, _time);

        Assert.Null(store);
        Assert.Contains("is damaged", problem);
        Assert.Contains("no launch request is accepted", problem);
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    [Theory]
    [InlineData("2026-11-20T16:00:00Z", 0)]
    [InlineData("2026-11-20T08:00:00-08:00", 0)]
    [InlineData("2026-11-20T21:30:00+05:30", 0)]
    [InlineData("2026-11-20T16:00:00.1234567+00:00", 1234567)]
    [InlineData("2026-11-20T16:00:00.1234567Z", 1234567)]
    [InlineData("2026-11-20T08:00:00.1234567-08:00", 1234567)]
    public void Complete_timestamp_forms_reopen_as_the_same_instant_and_keep_ids_protected(string timestamp, int ticks)
    {
        // Hand-built Z/offset fixtures supplement the writer's invariant round-trip form.
        WriteTimestampFixture(timestamp, timestamp, timestamp);
        var expected = _time.GetUtcNow().AddTicks(ticks);

        var store = Open();
        var record = store.Get("waiting")!;
        Assert.Equal(expected, record.QueuedAt);
        Assert.Equal(expected, record.ChangedAt);
        Assert.Equal(EnqueueStatus.Existing, store.Enqueue("waiting", "one").Status);
        Assert.Equal(EnqueueStatus.Used, store.Enqueue("used", "two").Status);
        Assert.Equal(EnqueueStatus.Conflict, store.Enqueue("used", "other").Status);
        Assert.False(store.Begin("used"));

        _time.SetUtcNow(expected + LaunchRequestStore.UsedKept - TimeSpan.FromTicks(1));
        Assert.Equal(EnqueueStatus.Used, Open().Enqueue("used", "two").Status);
        _time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(EnqueueStatus.Added, Open().Enqueue("used", "two").Status);
    }

    [Fact]
    public void A_changed_time_before_queued_time_refuses_the_store_without_erasing_evidence()
    {
        WriteTimestampFixture("2026-11-20T16:00:00Z", "2026-11-20T00:00:00Z", "2026-11-20T00:00:00Z");
        var before = File.ReadAllBytes(FilePath);

        var (store, problem) = LaunchRequestStore.Open(_folder, _time);

        Assert.Null(store);
        Assert.Contains("is damaged", problem);
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    void WriteTimestampFixture(string queuedAt, string changedAt, string finishedAt) =>
        File.WriteAllText(FilePath, $$"""
            {"version":1,"requests":[
            {"id":"waiting","state":"queued","textHash":"{{Hash("one")}}","queuedAt":"{{queuedAt}}","changedAt":"{{changedAt}}"}],
            "used":[{"id":"used","textHash":"{{Hash("two")}}","finishedAt":"{{finishedAt}}"}]}
            """);

    // Owner (Dec 14, 2026): a launch is never refused for the host's own bookkeeping; queued requests no longer fill the store.
    [Fact]
    public void Many_queued_requests_never_refuse_a_new_id()
    {
        var store = Open();
        for (var i = 0; i < 40; i++) { Assert.Equal(EnqueueStatus.Added, store.Enqueue($"req-{i}", "text").Status); }
        Assert.Equal(40, store.All().Count);
        Assert.Empty(_logged);
    }

    [Fact]
    public void The_same_id_with_different_text_is_a_conflict_that_keeps_the_first()
    {
        var store = Open();
        store.Enqueue("req-1", "one");

        var conflict = store.Enqueue("req-1", "two");

        Assert.Equal(EnqueueStatus.Conflict, conflict.Status);
        Assert.Equal(LaunchRequestState.Queued, conflict.Record!.State);
        Assert.Single(store.All());
    }

    // #2743: each id launches at most once, durably; the retention is only how long its outcome
    // is readable (reviewer's probe on #3404).
    [Fact]
    public void A_completed_id_cannot_be_launched_again_after_outcome_retention_and_restart()
    {
        var store = Open();
        store.Enqueue("req-1", "one");
        store.Begin("req-1");
        store.Launched("req-1", "session-a");
        _time.Advance(LaunchRequestStore.Retention);

        var reopened = Open();

        Assert.Equal(new EnqueueResult(EnqueueStatus.Used, null), reopened.Enqueue("req-1", "one"));
        Assert.False(reopened.Begin("req-1"));
        Assert.Equal(new EnqueueResult(EnqueueStatus.Conflict, null), reopened.Enqueue("req-1", "two"));
        Assert.False(reopened.Begin("req-1"));
    }

    [Fact]
    public void An_expired_outcome_is_not_readable_but_its_id_stays_used()
    {
        var store = Open();
        store.Enqueue("req-1", "one");
        store.Refuse("req-1", "busy");
        _time.Advance(LaunchRequestStore.Retention);

        Assert.Null(store.Get("req-1"));
        Assert.Empty(store.All());
        Assert.Equal(EnqueueStatus.Used, store.Enqueue("req-1", "one").Status);
        Assert.Null(store.Get("req-1"));
    }

    [Fact]
    public void A_used_id_survives_several_restarts()
    {
        var store = Open();
        store.Enqueue("req-1", "one");
        store.Fail("req-1", "failed");

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromDays(7));
            store = Open();
            Assert.Equal(EnqueueStatus.Used, store.Enqueue("req-1", "one").Status);
        }
        Assert.Contains("\"req-1\"", File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_file_from_before_used_ids_loads_and_its_finished_ids_stay_used()
    {
        var now = _time.GetUtcNow();
        File.WriteAllText(FilePath, $$"""
            {"version":1,"requests":[
            {"id":"old","state":"launched","textHash":"{{Hash("one")}}","session":"s-1","queuedAt":"{{now.AddHours(-25):o}}","changedAt":"{{now.AddHours(-25):o}}"},
            {"id":"recent","state":"refused","textHash":"{{Hash("two")}}","code":"busy","queuedAt":"{{now.AddMinutes(-5):o}}","changedAt":"{{now.AddMinutes(-5):o}}"}]}
            """);

        var store = Open();

        Assert.Null(store.Get("old"));
        Assert.Equal(EnqueueStatus.Used, store.Enqueue("old", "one").Status);
        Assert.Equal(EnqueueStatus.Conflict, store.Enqueue("old", "other").Status);
        Assert.Equal("busy", store.Get("recent")!.Code);
        _time.Advance(LaunchRequestStore.Retention);
        Assert.Equal(EnqueueStatus.Used, Open().Enqueue("recent", "two").Status);
    }

    [Theory]
    [InlineData("queued", false)]
    [InlineData("launched", false)]
    [InlineData("launched", true)]
    public void An_older_claim_without_a_display_role_reopens_without_losing_dedupe_evidence(string state, bool expired)
    {
        var now = _time.GetUtcNow();
        var session = state == "launched" ? "\"session\":\"session-a\"," : "";
        File.WriteAllText(FilePath, $$"""
            {"version":1,"requests":[
            {"id":"old","state":"{{state}}","textHash":"{{Hash("one")}}",{{session}}
             "claim":"assigned-slice","queuedAt":"{{now:o}}","changedAt":"{{now:o}}"}]}
            """);
        if (expired) { _time.Advance(LaunchRequestStore.Retention); }

        var store = Open();

        Assert.Equal(expired ? EnqueueStatus.Used : EnqueueStatus.Existing, store.Enqueue("old", "one").Status);
        Assert.Equal(EnqueueStatus.Conflict, store.Enqueue("old", "different").Status);
        if (!expired) { Assert.Equal("assigned-slice", store.Get("old")!.Claim); Assert.Null(store.Get("old")!.DisplayRole); }
        Assert.Equal(EnqueueStatus.Added, store.Enqueue("new", "two").Status);
    }

    [Theory]
    [InlineData("\"claim\":\"a\\nb\"")]
    [InlineData("\"claim\":\"assigned-slice\",\"displayRole\":\"unknown\"")]
    public void Invalid_stored_claim_metadata_still_refuses_without_erasing_evidence(string fields)
    {
        var now = _time.GetUtcNow();
        File.WriteAllText(FilePath, $$"""
            {"version":1,"requests":[
            {"id":"old","state":"queued","textHash":"{{Hash("one")}}",{{fields}},
             "queuedAt":"{{now:o}}","changedAt":"{{now:o}}"}]}
            """);
        var before = File.ReadAllBytes(FilePath);

        Assert.Null(LaunchRequestStore.Open(_folder, _time).Store);
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public void At_the_used_id_cap_a_new_id_launches_and_the_oldest_used_id_without_an_intent_is_forgotten()
    {
        var start = _time.GetUtcNow().AddDays(-2);
        var used = Enumerable.Range(0, LaunchRequestStore.MaxUsedIds)
            .Select(i => $$"""{"id":"u{{i}}","textHash":"{{Hash("x")}}","finishedAt":"{{start.AddMinutes(i):o}}"}""");
        // The oldest holds a kept intent (perhaps a live process): it is never the one forgotten.
        File.WriteAllText(FilePath, $$"""{"version":2,"requests":[],"used":[{{string.Join(",", used)}}],"intents":[{"id":"u0","principal":"agent:h/s"}]}""");

        var store = Open();
        Assert.Equal(EnqueueStatus.Added, store.Enqueue("new", "one").Status);

        var line = Assert.Single(_logged);
        Assert.Contains("u1 ", line);
        Assert.Contains("forgotten", line);
        Assert.Equal(EnqueueStatus.Used, store.Enqueue("u0", "x").Status);
        Assert.Equal(EnqueueStatus.Used, store.Enqueue("u2", "x").Status);
        Assert.Equal(EnqueueStatus.Added, store.Enqueue("u1", "x").Status);
        // The file stays whole: the next start reads it and still knows the kept intent.
        Assert.NotNull(Open().Intent("u0"));
    }

    [Fact]
    public void At_the_record_cap_the_oldest_finished_outcome_becomes_a_used_id_and_a_queued_one_stays()
    {
        var now = _time.GetUtcNow();
        var rows = Enumerable.Range(0, LaunchRequestStore.MaxRecords - 1)
            .Select(i => $$"""{"id":"r{{i}}","state":"refused","textHash":"{{Hash("x")}}","code":"x","queuedAt":"{{now.AddHours(-12):o}}","changedAt":"{{now.AddHours(-12).AddSeconds(i):o}}"}""")
            .Prepend($$"""{"id":"waiting","state":"queued","textHash":"{{Hash("w")}}","queuedAt":"{{now.AddDays(-3):o}}","changedAt":"{{now.AddDays(-3):o}}"}""");
        File.WriteAllText(FilePath, $$"""{"version":1,"requests":[{{string.Join(",", rows)}}],"used":[]}""");

        var store = Open();
        Assert.Equal(EnqueueStatus.Added, store.Enqueue("new", "one").Status);

        var line = Assert.Single(_logged);
        Assert.Contains("r0 ", line);
        Assert.Null(store.Get("r0"));
        Assert.Equal(EnqueueStatus.Used, store.Enqueue("r0", "x").Status);
        Assert.Equal(LaunchRequestState.Queued, store.Get("waiting")!.State);
        Assert.NotNull(store.Get("r1"));
    }

    [Fact]
    public void With_nothing_finished_to_drop_the_store_runs_over_its_cap_and_still_launches()
    {
        var now = _time.GetUtcNow().ToString("o");
        var rows = Enumerable.Range(0, LaunchRequestStore.MaxRecords)
            .Select(i => $$"""{"id":"q{{i}}","state":"queued","textHash":"{{Hash("x")}}","queuedAt":"{{now}}","changedAt":"{{now}}"}""");
        File.WriteAllText(FilePath, $$"""{"version":1,"requests":[{{string.Join(",", rows)}}],"used":[]}""");

        var store = Open();
        Assert.Equal(EnqueueStatus.Added, store.Enqueue("new", "one").Status);

        Assert.Contains("launching anyway", Assert.Single(_logged));
        Assert.Equal(LaunchRequestStore.MaxRecords + 1, Open().All().Count);
    }

    // Documented: past the age bound an id is forgotten and may be used again.
    [Fact]
    public void A_used_id_is_forgotten_only_after_the_age_bound()
    {
        var store = Open();
        store.Enqueue("req-1", "one");
        store.Refuse("req-1", "busy");
        store.Enqueue("req-2", "two");
        _time.Advance(TimeSpan.FromDays(1));
        store.Refuse("req-2", "busy");

        _time.Advance(LaunchRequestStore.UsedKept - TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1));
        Assert.Equal(EnqueueStatus.Used, Open().Enqueue("req-1", "one").Status);

        _time.Advance(TimeSpan.FromMinutes(1));
        var store2 = Open();
        Assert.Equal(EnqueueStatus.Used, store2.Enqueue("req-2", "two").Status);
        Assert.Equal(EnqueueStatus.Added, store2.Enqueue("req-1", "one").Status);
    }

    [Theory]
    [InlineData("""{"version":1,"requests":[],"used":{}}""")]
    [InlineData("""{"version":1,"requests":[],"used":[{"id":"a","textHash":"00","finishedAt":"2026-11-20T00:00:00Z"}]}""")]
    [InlineData("""{"version":1,"requests":[],"used":[{"id":"a","textHash":"HASH"}]}""")]
    [InlineData("""{"version":1,"requests":[],"used":[{"id":"a","textHash":"HASH","finishedAt":"2026-11-20T00:00:00Z"},{"id":"a","textHash":"HASH","finishedAt":"2026-11-20T00:00:00Z"}]}""")]
    [InlineData("""{"version":1,"requests":[{"id":"a","state":"queued","textHash":"HASH","queuedAt":"2026-11-20T00:00:00Z","changedAt":"2026-11-20T00:00:00Z"}],"used":[{"id":"a","textHash":"HASH","finishedAt":"2026-11-20T00:00:00Z"}]}""")]
    public void A_damaged_used_id_list_is_refused_and_left_in_place(string json)
    {
        File.WriteAllText(FilePath, json.Replace("HASH", Hash("x"), StringComparison.Ordinal));
        var before = File.ReadAllBytes(FilePath);

        Assert.Null(LaunchRequestStore.Open(_folder, _time).Store);
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    static readonly Guid Grant = Guid.Parse("6f1d2c3b-0000-4000-8000-000000000001");

    LaunchRequestStore QueueWithIntent(string id = "req-1", bool metadata = true)
    {
        var store = Open();
        var fields = new AgentBridge.Protocol.LaunchRequest { Request = id, Claim = "agent-bridge#5677|builder", EndWhenIdle = true, DisplayRole = "builder",
            QueueDeadline = _time.GetUtcNow().AddMinutes(10) };
        var added = store.Enqueue(id, "binding with the secret prompt", metadata ? fields : null,
            new LaunchIntent("agent:host-a/session-1") { Prompt = "the secret prompt", Grant = Grant, Generation = 3 });
        Assert.Equal(EnqueueStatus.Added, added.Status);
        return store;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void An_older_claim_only_intent_survives_restart_and_keeps_its_authority_and_dedupe_evidence(bool launched, bool expired)
    {
        var store = QueueWithIntent();
        if (launched)
        {
            Assert.True(store.Begin("req-1"));
            Assert.True(store.Launched("req-1", "session-a"));
        }
        if (expired) { _time.Advance(LaunchRequestStore.Retention); store = Open(); }
        var expected = store.Intent("req-1")! with { DisplayRole = null };
        var json = JsonNode.Parse(File.ReadAllText(FilePath))!;
        foreach (var record in json["requests"]!.AsArray()) { record!.AsObject().Remove("displayRole"); }
        json["intents"]![0]!.AsObject().Remove("displayRole");
        File.WriteAllText(FilePath, json.ToJsonString());

        store = Open();

        Assert.Equal(expected, store.Intent("req-1"));
        Assert.Equal(expired ? EnqueueStatus.Used : EnqueueStatus.Existing, store.Enqueue("req-1", "binding with the secret prompt").Status);
        Assert.Equal(EnqueueStatus.Conflict, store.Enqueue("req-1", "different").Status);
        Assert.Equal(EnqueueStatus.Added, store.Enqueue("new", "two").Status);
        Assert.Equal(expected, Open().Intent("req-1"));
        if (expired)
        {
            _time.Advance(LaunchRequestStore.UsedKept);
            store = Open();
            Assert.Equal(expected, store.Intent("req-1"));
            Assert.Equal(EnqueueStatus.Used, store.Enqueue("req-1", "binding with the secret prompt").Status);
            Assert.False(store.Begin("req-1"));
        }
    }

    [Theory]
    [InlineData("a\nb", null)]
    [InlineData("assigned-slice", "unknown")]
    public void Invalid_retained_intent_metadata_still_refuses_without_erasing_evidence(string claim, string? role)
    {
        var store = QueueWithIntent();
        store.Begin("req-1");
        store.Launched("req-1", "session-a");
        _time.Advance(LaunchRequestStore.Retention);
        Open();
        var json = JsonNode.Parse(File.ReadAllText(FilePath))!;
        var intent = json["intents"]![0]!.AsObject();
        intent["claim"] = claim;
        if (role is null) { intent.Remove("displayRole"); }
        else { intent["displayRole"] = role; }
        File.WriteAllText(FilePath, json.ToJsonString());
        var before = File.ReadAllBytes(FilePath);

        var (reopened, problem) = LaunchRequestStore.Open(_folder, _time);

        Assert.Null(reopened);
        Assert.Contains("is damaged", problem);
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public void A_new_claim_only_intent_is_still_refused_before_it_is_stored()
    {
        var store = Open();

        Assert.Throws<ArgumentException>(() => store.Enqueue("req-1", "binding",
            new LaunchRequest { Request = "req-1", Claim = "assigned-slice" },
            new LaunchIntent("agent:h/s") { Prompt = "p" }));

        Assert.Empty(store.All());
        Assert.Null(store.Intent("req-1"));
    }

    [Fact]
    public void A_pending_intent_survives_a_restart_with_its_prompt_binding_and_authority()
    {
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute); }
        File.WriteAllText(FilePath + ".tmp", "a prompt left by an interrupted save");
        QueueWithIntent();
        Assert.True(PrivateFolder.IsPrivate(_folder));
        if (!OperatingSystem.IsWindows()) { Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath)); }

        var intent = Open().Intent("req-1")!;

        Assert.Equal("agent:host-a/session-1", intent.Principal);
        Assert.Equal("the secret prompt", intent.Prompt);
        Assert.Equal("binding with the secret prompt", intent.Binding);
        Assert.Equal((Grant, 3L), (intent.Grant!.Value, intent.Generation!.Value));
        Assert.Equal(("agent-bridge#5677|builder", true, "builder"), (intent.Claim, intent.EndWhenIdle!.Value, intent.DisplayRole));
        Assert.Equal(_time.GetUtcNow().AddMinutes(10), intent.QueueDeadline);
    }

    [Fact]
    public void Starting_deletes_the_prompt_but_keeps_authority_past_restart_and_receipt_expiry_until_released()
    {
        var store = QueueWithIntent();
        Assert.True(store.Begin("req-1"));
        Assert.DoesNotContain("secret prompt", File.ReadAllText(FilePath));
        Assert.True(store.Launched("req-1", "session-a"));
        _time.Advance(LaunchRequestStore.Retention);

        store = Open();
        Assert.Null(store.Get("req-1"));
        var kept = store.Intent("req-1")!;
        Assert.Equal((null, null), (kept.Prompt, kept.Binding));
        Assert.Equal(("agent:host-a/session-1", 3L, "agent-bridge#5677|builder"), (kept.Principal, kept.Generation!.Value, kept.Claim));

        // A possibly live process keeps its id used past the usual age bound, until its intent is released.
        _time.Advance(LaunchRequestStore.UsedKept);
        Assert.Equal(EnqueueStatus.Used, Open().Enqueue("req-1", "binding with the secret prompt").Status);
        Assert.True(store.Release("req-1"));
        Assert.Null(Open().Intent("req-1"));
        Assert.Equal(EnqueueStatus.Added, Open().Enqueue("req-1", "binding with the secret prompt").Status);
    }

    [Fact]
    public void A_launch_settled_before_starting_drops_its_whole_intent()
    {
        var store = QueueWithIntent();

        Assert.True(store.Refuse("req-1", "kill-switch"));

        Assert.Null(store.Intent("req-1"));
        Assert.DoesNotContain("session-1", File.ReadAllText(FilePath));
    }

    [Fact]
    public void An_intent_is_released_only_once_its_launch_has_an_outcome()
    {
        var store = QueueWithIntent();
        Assert.False(store.Release("req-1"));
        store.Begin("req-1");
        Assert.False(store.Release("req-1"));
        Assert.False(store.Release("unknown"));

        store.Fail("req-1", "agent-exited");

        Assert.True(store.Release("req-1"));
        Assert.Null(store.Intent("req-1"));
        Assert.Equal(LaunchRequestState.Failed, store.Get("req-1")!.State);
    }

    [Fact]
    public void An_expired_receipt_reads_as_expired_and_is_never_launched_again()
    {
        var store = QueueWithIntent();
        store.Begin("req-1");
        store.Launched("req-1", "session-a");
        Assert.False(store.Expired("req-1"));
        Assert.False(store.Expired("unknown"));

        _time.Advance(LaunchRequestStore.Retention);

        var reopened = Open();
        Assert.True(reopened.Expired("req-1"));
        Assert.Null(reopened.Get("req-1"));
        Assert.Equal(EnqueueStatus.Used, reopened.Enqueue("req-1", "binding with the secret prompt").Status);
        Assert.False(reopened.Begin("req-1"));
    }

    [Theory]
    [InlineData("""{"id":"other","principal":"agent:h/s"}""")]
    [InlineData("""{"id":"req-1","principal":"agent:h/s","binding":"changed binding","prompt":"p"}""")]
    [InlineData("""{"id":"req-1","principal":"agent:h/s","binding":"binding with the secret prompt"}""")]
    [InlineData("""{"id":"req-1","principal":"","binding":"binding with the secret prompt","prompt":"p"}""")]
    [InlineData("""{"id":"req-1","principal":"agent:h/s","binding":"binding with the secret prompt","prompt":"p","generation":1}""")]
    [InlineData("""{"id":"req-1","principal":"agent:h/s","binding":"binding with the secret prompt","prompt":"p","grant":"00000000-0000-0000-0000-000000000000","generation":1}""")]
    [InlineData("""{"id":"req-1","principal":"agent:h/s","binding":"binding with the secret prompt","prompt":42}""")]
    [InlineData("""{"id":"req-1","principal":"agent:h/s","binding":"binding with the secret prompt","prompt":"p","endWhenIdle":true}""")]
    [InlineData("null")]
    [InlineData("""{"id":"req-1","principal":"agent:h/\uD800","binding":"binding with the secret prompt","prompt":"p"}""")]
    [InlineData("""{"id":"req-1","principal":"agent:h/s","binding":"binding with the secret prompt","prompt":"p","claim":"\uDC00"}""")]
    public void A_damaged_intent_refuses_the_store_and_is_left_in_place(string intent)
    {
        QueueWithIntent(metadata: false);
        Assert.Null(Open().Intent("req-1")!.Claim);
        var text = File.ReadAllText(FilePath);
        var at = text.IndexOf("\"intents\"", StringComparison.Ordinal);
        Assert.True(at > 0);
        File.WriteAllText(FilePath, text[..at] + "\"intents\":[" + intent + "]}");
        var before = File.ReadAllBytes(FilePath);

        var (store, problem) = LaunchRequestStore.Open(_folder, _time);

        Assert.Null(store);
        Assert.Contains("is damaged", problem);
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public void An_intent_that_could_not_be_written_exactly_is_refused()
    {
        var store = Open();
        Assert.Throws<ArgumentException>(() => store.Enqueue("req-1", "binding \uD800", intent: new LaunchIntent("agent:h/s") { Prompt = "p" }));
        Assert.Throws<ArgumentException>(() => store.Enqueue("req-1", "binding", intent: new LaunchIntent("agent:h/s") { Prompt = "p", Grant = Grant, Generation = 0 }));
        Assert.Throws<ArgumentException>("intent", () => store.Enqueue("req-1", "binding", new AgentBridge.Protocol.LaunchRequest { Request = "req-1", Claim = "claim \uD800", DisplayRole = "builder" },
            new LaunchIntent("agent:h/s") { Prompt = "p" }));
        Assert.Null(store.Get("req-1"));
    }

    [Fact]
    public void Only_a_store_holding_intents_is_written_in_the_version_an_older_host_refuses()
    {
        var store = QueueWithIntent();
        Assert.Contains("\"version\": 2", File.ReadAllText(FilePath));

        store.Refuse("req-1", "kill-switch");

        Assert.Contains("\"version\": 1", File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_legacy_version_file_holding_intents_is_damage()
    {
        QueueWithIntent();
        File.WriteAllText(FilePath, File.ReadAllText(FilePath).Replace("\"version\": 2", "\"version\": 1", StringComparison.Ordinal));

        Assert.Null(LaunchRequestStore.Open(_folder, _time).Store);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_version_two_file_without_intents_is_damage_and_kept_exactly(bool empty)
    {
        QueueWithIntent();
        var json = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
        json.Remove("intents");
        if (empty) { json["intents"] = new JsonArray(); }
        var damaged = json.ToJsonString();
        File.WriteAllText(FilePath, damaged);

        var (store, problem) = LaunchRequestStore.Open(_folder, _time);

        Assert.Null(store);
        Assert.Contains("is damaged", problem);
        Assert.Equal(damaged, File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_prompt_kept_on_a_started_record_is_damage()
    {
        var store = QueueWithIntent();
        store.Begin("req-1");
        var text = File.ReadAllText(FilePath);
        File.WriteAllText(FilePath, text.Replace("\"principal\"", "\"binding\":\"binding with the secret prompt\",\"prompt\":\"p\",\"principal\"", StringComparison.Ordinal));

        Assert.Null(LaunchRequestStore.Open(_folder, _time).Store);
    }

    static string Hash(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan())));

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("a/b")]
    public void An_id_outside_the_length_and_character_limits_is_refused(string id)
    {
        var store = Open();
        Assert.Equal(EnqueueStatus.InvalidId, store.Enqueue(id, "one").Status);
        Assert.Equal(EnqueueStatus.InvalidId, store.Enqueue(new string('a', LaunchRequestStore.MaxIdLength + 1), "one").Status);
        Assert.Empty(store.All());
    }
}
