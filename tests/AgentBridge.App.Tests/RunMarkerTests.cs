using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class RunMarkerTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-run-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 17, 20, 0, 0, TimeSpan.Zero));
    readonly List<RunMarker> markers = [];

    public void Dispose()
    {
        foreach (var marker in markers) { marker.Dispose(); }
        if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); }
    }

    RunMarker Start(string version)
    {
        var marker = RunMarker.Start(folder, version, clock);
        markers.Add(marker);
        return marker;
    }

    PreviousRun ReadCurrent() => Directory.GetFiles(folder, "run-marker*.json")
        .Select(file => System.Text.Json.JsonSerializer.Deserialize<PreviousRun>(File.ReadAllText(file))!)
        .OrderByDescending(run => run.StartedAt).First();

    [Fact]
    public void Start_leaves_version_and_time_and_complete_makes_the_next_start_clean()
    {
        Assert.False(RunMarker.ReadPrevious(folder).Unclean);
        var marker = Start("1.2.3");
        Assert.False(marker.Previous.Unclean);
        var previous = ReadCurrent();
        Assert.True(previous.Unclean);
        Assert.Equal("1.2.3", previous.Version);
        Assert.Equal(clock.GetUtcNow(), previous.StartedAt);
        marker.Complete();
        marker.Complete();
        Assert.False(RunMarker.ReadPrevious(folder).Unclean);
    }

    [Fact]
    public void A_second_start_keeps_the_unclean_previous_run_before_writing_its_own_marker()
    {
        Start("1.2.3").Dispose();
        var started = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromMinutes(2));
        var next = Start("1.2.3");
        Assert.True(next.Previous.Unclean);
        Assert.Null(next.EndedForUpdate);
        Assert.Equal("1.2.3", next.Previous.Version);
        Assert.Equal(started, next.Previous.StartedAt);
        Assert.Equal("1.2.3", ReadCurrent().Version);
        Assert.Equal(clock.GetUtcNow(), ReadCurrent().StartedAt);
        next.Complete();
        Assert.False(RunMarker.ReadPrevious(folder).Unclean);
    }

    // Owner P0 (Dec 12): Update.exe ends every process of the installation, so a run that simply stopped under an older version
    // is an update, not a crash to offer or report. A run that recorded a crash or a hang keeps its evidence across the update.
    [Theory, InlineData("none", false), InlineData("crash", true), InlineData("hang", true)]
    public void A_run_an_update_ended_is_not_unclean_but_a_recorded_crash_or_hang_still_is(string evidence, bool unclean)
    {
        var old = Start("1.2.3");
        if (evidence == "crash") { old.RecordCrash(new InvalidOperationException("x")); }
        if (evidence == "hang") { old.RecordHang(1, TimeSpan.FromSeconds(30), ["line"]); }
        old.Dispose();
        var next = Start("1.2.4");
        Assert.Equal((unclean, unclean ? null : "1.2.3"), (next.Previous.Unclean, next.EndedForUpdate));
        Assert.Equal(unclean, next.Reports.HasReports);
        next.Complete();
        Assert.False(RunMarker.ReadPrevious(folder).Unclean);
    }

    // slipgates-feedback recovery reports (Dec 14): Update.exe also ends the app for an update it did not start (its host's, another profile's), and
    // one that fails restarts the same version. A run still going when the update began is not a crash; one already gone still is.
    [Fact]
    public void A_run_still_going_when_an_update_began_is_not_unclean_at_the_same_version()
    {
        var live = Start("1.2.3");
        var gone = RunMarker.Start(Path.Combine(folder, "other"), "1.2.3", clock);
        gone.Dispose();

        Assert.Equal(1, RunMarker.MarkLiveRunsForUpdate(folder));
        live.Dispose();
        clock.Advance(TimeSpan.FromMinutes(1));

        var next = Start("1.2.3");
        Assert.Equal((false, "1.2.3"), (next.Previous.Unclean, next.EndedForUpdate));
        Assert.False(next.Reports.HasReports);
        Assert.Empty(Directory.GetFiles(folder, "*.update"));
        var other = RunMarker.Start(Path.Combine(folder, "other"), "1.2.3", clock);
        markers.Add(other);
        Assert.True(other.Previous.Unclean);
    }

    [Theory, InlineData("none", false), InlineData("crash", true)]
    public void A_run_closing_for_another_profiles_update_is_not_unclean_unless_it_crashed(string evidence, bool unclean)
    {
        var closing = Start("1.2.3");
        closing.EndingForUpdate();
        if (evidence == "crash") { closing.RecordCrash(new InvalidOperationException("x")); }
        closing.Dispose();

        Assert.Equal(unclean, Start("1.2.3").Previous.Unclean);
    }

    // Owner (Dec 14): no crash dialog on the start after the app closed for an update, even with an earlier run's report kept to retry.
    [Theory, InlineData("newer"), InlineData("marked"), InlineData("closing"), InlineData("completed"), InlineData("completed-newer")]
    public void The_start_after_an_update_ended_the_app_offers_no_recovery_dialog(string path)
    {
        Start("1.2.3").Dispose();
        var ended = Start("1.2.3");
        Assert.True(ended.Reports.HasReports);
        if (path == "marked") { RunMarker.MarkLiveRunsForUpdate(folder); }
        if (path is "closing" or "completed" or "completed-newer") { ended.EndingForUpdate(); }
        if (path.StartsWith("completed")) { ended.Complete(); }
        ended.Dispose();

        var next = Start(path.EndsWith("newer") ? "1.2.4" : "1.2.3");
        Assert.Equal((false, path.StartsWith("completed") ? null : "1.2.3", true, true, false),
            (next.Previous.Unclean, next.EndedForUpdate, next.Reports.HasReports, next.StartedAfterUpdate, next.RetryKeptReports));
        Assert.Null(new RecoveryOffer(next.Previous).Take(isForeground: true, dialogReady: true));
        next.Complete();
        Assert.True(Start("1.2.4").RetryKeptReports);
    }

    [Fact]
    public void A_run_that_completes_after_an_update_began_leaves_nothing_for_the_next_start()
    {
        var run = Start("1.2.3");
        run.EndingForUpdate();
        run.Complete();

        Assert.Empty(Directory.GetFiles(folder, "*.update"));
        Start("1.2.3").Dispose();
        Assert.True(Start("1.2.3").Previous.Unclean);
    }

    // #6741: each unclean run counts once against its version, so a report says how often that version failed on this profile.
    [Fact]
    public void Unclean_exits_count_per_version_once_each_and_never_for_an_update()
    {
        Start("1.2.3").Dispose();
        var second = Start("1.2.3");
        Assert.Equal(1, second.Previous.UncleanExits);
        second.Dispose();
        var third = Start("1.2.3");
        Assert.Equal(2, third.Previous.UncleanExits);
        Assert.DoesNotContain("UncleanExits", File.ReadAllText(Directory.GetFiles(folder, "run-marker*.json").Single()));
        third.Dispose();
        var updated = Start("1.2.4");
        Assert.Null(updated.Previous.UncleanExits);
        updated.RecordCrash(new InvalidOperationException());
        updated.Dispose();
        var crashed = Start("1.2.4");
        Assert.Equal(1, crashed.Previous.UncleanExits);
        crashed.Complete();
        // A marker whose cleanup failed is read again later, after others: it still counts once.
        Assert.Equal(2, UncleanExitCount.Add(folder, [("run-marker.a.json", "1.2.4")])!["1.2.4"]);
        Assert.Equal(3, UncleanExitCount.Add(folder, [("run-marker.b.json", "1.2.4"), ("run-marker.c.json", "private-build")])!["1.2.4"]);
        var again = UncleanExitCount.Add(folder, [("run-marker.a.json", "1.2.4")])!;
        Assert.Equal((3, 2), (again["1.2.4"], again["1.2.3"]));
        Assert.Equal(2, again.Count);
    }

    [Fact]
    public void Every_abandoned_instance_counts_not_only_the_one_reported()
    {
        var first = Start("1.2.3");
        var second = Start("1.2.3");
        first.Dispose();
        second.Dispose();
        Assert.Equal(2, Start("1.2.3").Previous.UncleanExits);
    }

    [Fact]
    public void Concurrent_instances_do_not_recover_or_overwrite_a_running_instances_crash()
    {
        var first = Start("first");
        RunMarker? second = null;
        try
        {
            first.RecordCrash(new InvalidOperationException());
            second = Start("second");
            Assert.False(second.Previous.Unclean);
            Assert.False(RunMarker.ReadPrevious(folder).Unclean);
            second.Complete();
            Assert.IsAssignableFrom<IDisposable>(first).Dispose();
            Assert.Contains(nameof(InvalidOperationException), RunMarker.ReadPrevious(folder).Crash);
        }
        finally { (first as object as IDisposable)?.Dispose(); (second as object as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void Completing_one_instance_cannot_delete_another_instances_record()
    {
        var first = Start("first");
        var second = Start("second");
        try
        {
            first.Complete();
            Assert.Single(Directory.GetFiles(folder, "run-marker*.json"));
            Assert.IsAssignableFrom<IDisposable>(second).Dispose();
            Assert.Equal("second", RunMarker.ReadPrevious(folder).Version);
        }
        finally { (first as object as IDisposable)?.Dispose(); (second as object as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void Startup_recovers_abandoned_evidence_but_leaves_the_running_instance_owned()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "run-marker.abandoned.json"),
            System.Text.Json.JsonSerializer.Serialize(new PreviousRun(true, "abandoned", clock.GetUtcNow())));
        clock.Advance(TimeSpan.FromMinutes(1));
        var live = Start("live");
        Assert.Equal("abandoned", live.Previous.Version);
        RunMarker? next = null;
        try
        {
            next = Start("next");
            Assert.False(next.Previous.Unclean);
            next.Complete();
            Assert.IsAssignableFrom<IDisposable>(live).Dispose();
            Assert.Equal("live", RunMarker.ReadPrevious(folder).Version);
        }
        finally { (live as object as IDisposable)?.Dispose(); (next as object as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void Competing_start_cannot_recover_the_same_record_while_the_first_start_saves()
    {
        Start("abandoned").Dispose();
        PreviousRun? competing = null;
        RunMarker.WriteFileOverride = (target, bytes) =>
        {
            RunMarker.WriteFileOverride = null;
            var other = Start("competing");
            competing = other.Previous;
            other.Complete();
            File.WriteAllBytes(target, bytes);
        };
        try
        {
            var recovered = Start("recovering");
            Assert.Equal("abandoned", recovered.Previous.Version);
            Assert.NotNull(competing);
            Assert.False(competing.Unclean);
            recovered.Complete();
            Assert.False(RunMarker.ReadPrevious(folder).Unclean);
        }
        finally { RunMarker.WriteFileOverride = null; }
    }

    [Fact]
    public void Read_only_recovered_record_does_not_disable_the_new_marker_or_release_its_lease()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Start("abandoned").Dispose();
        var old = Assert.Single(Directory.GetFiles(folder, "*.json"));
        File.SetAttributes(old, FileAttributes.ReadOnly);
        try
        {
            var recovered = Start("recovering");
            Assert.Equal("abandoned", recovered.Previous.Version);
            Assert.Contains(nameof(UnauthorizedAccessException), Assert.Single(recovered.RecoveryWarnings));
            var file = Assert.Single(Directory.GetFiles(folder, "*.json"), file => file != old);
            using var competingOwner = UserLock.TryTake(file + ".lock");
            Assert.Null(competingOwner);
            recovered.Complete();
            Assert.False(File.Exists(file));
            recovered.RecordCrash(new InvalidOperationException());
            Assert.Contains(nameof(InvalidOperationException), File.ReadAllText(file));
        }
        finally { File.SetAttributes(old, FileAttributes.Normal); }
    }

    [Fact]
    public void Recovery_consumes_every_abandoned_record_only_after_a_durable_save_and_preserves_live_runs()
    {
        var live = Start("live");
        var old = Path.Combine(folder, "run-marker.old.json");
        var latest = Path.Combine(folder, "run-marker.latest.json");
        var corrupt = Path.Combine(folder, "run-marker.corrupt.json");
        File.WriteAllText(old, System.Text.Json.JsonSerializer.Serialize(new PreviousRun(true, "old", clock.GetUtcNow().AddMinutes(-1))));
        File.WriteAllText(latest, System.Text.Json.JsonSerializer.Serialize(new PreviousRun(true, "latest", clock.GetUtcNow())));
        File.WriteAllText(corrupt, "{broken");
        RunMarker.WriteFileOverride = (_, _) => throw new IOException("Synthetic failed replacement");
        try { Assert.Throws<IOException>(() => Start("failed")); }
        finally { RunMarker.WriteFileOverride = null; }
        Assert.All(new[] { old, latest, corrupt }, file => Assert.True(File.Exists(file)));
        var recovered = Start("recovering");
        Assert.Equal("latest", recovered.Previous.Version);
        Assert.Equal(2, Directory.GetFiles(folder, "*.json").Length);
        Assert.All(new[] { old, latest, corrupt }, file => Assert.False(File.Exists(file)));
        recovered.Complete();
        var next = Start("next");
        Assert.False(next.Previous.Unclean);
        next.Complete();
        live.Dispose();
        Assert.Equal("live", RunMarker.ReadPrevious(folder).Version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{broken")]
    [InlineData("null")]
    [InlineData("{}")]
    public void An_empty_or_corrupt_marker_is_unclean_without_throwing(string contents)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "run-marker.json"), contents);
        Assert.True(RunMarker.ReadPrevious(folder).Unclean);
    }

    [Fact]
    public void Hang_evidence_uses_the_clock_and_redacts_every_free_text_field_before_writing()
    {
        var credential = "ghp_" + new string('x', 30);
        var marker = Start(credential);
        clock.Advance(TimeSpan.FromSeconds(15));
        marker.RecordHang(42, TimeSpan.FromSeconds(15), ["diagnostic " + credential]);
        var previous = ReadCurrent();
        var hang = Assert.IsType<HangRecord>(previous.Hang);
        Assert.Equal(clock.GetUtcNow(), hang.At);
        Assert.Equal(42, hang.ThreadId);
        Assert.Equal(15, hang.SecondsStalled);
        Assert.Contains(FeedbackRedactor.Mark, Assert.Single(hang.LastLogLines));
        Assert.DoesNotContain(credential, File.ReadAllText(Assert.Single(Directory.GetFiles(folder, "*.json"))));
    }

    [Fact]
    public void A_crash_keeps_type_and_frames_but_never_the_exception_message_or_transcript()
    {
        var marker = Start("1");
        var error = Assert.Throws<InvalidOperationException>((Action)Crash);
        marker.RecordCrash(error);
        marker.Complete();
        marker.Dispose();
        var previous = RunMarker.ReadPrevious(folder);
        Assert.True(previous.Unclean);
        Assert.Contains(nameof(InvalidOperationException), previous.Crash);
        Assert.Contains("RunMarkerTests.Crash", previous.Crash);
        Assert.DoesNotContain("private conversation", File.ReadAllText(Assert.Single(Directory.GetFiles(folder, "*.json"))));
    }

    static void Crash() => throw new InvalidOperationException("private conversation");

    [Fact]
    public void Crash_hresult_matches_the_outer_exception_and_an_unknown_crash_clears_it()
    {
        var marker = Start("1");
        var error = new InvalidOperationException("private wrapper",
            new System.Runtime.InteropServices.COMException("private inner", -1));
        marker.RecordCrash(error);
        Assert.Equal(error.HResult, ReadCurrent().CrashHResult);

        marker.RecordCrash(null);
        marker.Dispose();
        var previous = RunMarker.ReadPrevious(folder);
        Assert.Equal("Unknown exception", previous.Crash);
        Assert.Null(previous.CrashHResult);
    }

    [Fact]
    public void Crash_descriptions_include_nested_and_aggregate_inner_types_and_frames_without_private_text()
    {
        var inner = Assert.Throws<ArgumentException>((Action)InnerCrash);
        var error = new System.Reflection.TargetInvocationException("private wrapper",
            new AggregateException("private aggregate", inner, new IOException("private IO message")));
        var marker = Start("1");
        marker.RecordCrash(error);
        marker.Dispose();
        var description = Assert.IsType<string>(RunMarker.ReadPrevious(folder).Crash);
        Assert.Contains(nameof(System.Reflection.TargetInvocationException), description);
        Assert.Contains(nameof(AggregateException), description);
        Assert.Contains(nameof(ArgumentException), description);
        Assert.Contains(nameof(IOException), description);
        Assert.Contains("RunMarkerTests.InnerCrash", description);
        Assert.DoesNotContain("private", description);
        Assert.DoesNotContain("RunMarkerTests.cs", description);
        Assert.Equal(RunMarker.DescribeCrash(error), description);
    }

    [Fact]
    public void Crash_descriptions_keep_each_exceptions_HResult_but_not_its_message()
    {
        var error = new InvalidOperationException("private text", new System.Runtime.InteropServices.COMException("private com text", unchecked((int)0x80040111)));
        var description = RunMarker.DescribeCrash(error);
        Assert.Contains("0x80040111", description);
        Assert.Contains("0x80131509", description);
        Assert.DoesNotContain("private", description);
    }

    static void InnerCrash() => throw new ArgumentException("private inner conversation");

    [Fact]
    public void A_late_watchdog_callback_does_not_recreate_a_completed_marker()
    {
        var marker = Start("1");
        marker.Complete();
        marker.RecordHang(42, TimeSpan.FromSeconds(15), ["diagnostic"]);
        Assert.False(RunMarker.ReadPrevious(folder).Unclean);
    }

    [Fact]
    public void A_crash_during_window_teardown_restores_evidence_even_after_complete()
    {
        var marker = Start("1");
        marker.Complete();
        marker.RecordCrash(new InvalidOperationException("private conversation"));
        marker.Dispose();
        Assert.True(RunMarker.ReadPrevious(folder).Unclean);
        Assert.Contains(nameof(InvalidOperationException), RunMarker.ReadPrevious(folder).Crash);
    }

    [Fact]
    public void A_private_key_spanning_log_lines_is_removed_before_the_tail_is_bounded()
    {
        var marker = Start("1");
        var material = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("synthetic-material"));
        marker.RecordHang(42, TimeSpan.FromSeconds(15),
            ["-----BEGIN PRIVATE KEY-----", .. Enumerable.Repeat(material, 45), "-----END PRIVATE KEY-----"]);
        Assert.DoesNotContain(material, File.ReadAllText(Assert.Single(Directory.GetFiles(folder, "*.json"))));
    }

    [Theory]
    [InlineData("start", 0)]
    [InlineData("start", 7)]
    [InlineData("crash", 0)]
    [InlineData("crash", 7)]
    [InlineData("hang", 0)]
    [InlineData("hang", 7)]
    public void A_failed_or_truncated_write_preserves_the_old_marker_and_removes_the_temporary_file(string operation, int written)
    {
        var marker = Start("1");
        var file = Assert.Single(Directory.GetFiles(folder, "*.json"));
        var before = File.ReadAllBytes(file);
        if (operation == "start") { marker.Dispose(); }
        RunMarker.WriteFileOverride = (target, bytes) =>
        {
            Assert.Equal(Path.GetDirectoryName(file), Path.GetDirectoryName(target));
            File.WriteAllBytes(target, bytes[..written]);
            throw new IOException("Simulated incomplete write");
        };
        try
        {
            Action update = operation switch
            {
                "start" => () => Start("2"),
                "crash" => () => marker.RecordCrash(new InvalidOperationException()),
                _ => () => marker.RecordHang(42, TimeSpan.FromSeconds(15), ["diagnostic"]),
            };
            Assert.Throws<IOException>(update);
            Assert.Equal(before, File.ReadAllBytes(file));
            Assert.Equal(file, Assert.Single(Directory.GetFiles(folder, "*.json")));
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
            Assert.Equal("1", ReadCurrent().Version);
        }
        finally { RunMarker.WriteFileOverride = null; }
    }
}
