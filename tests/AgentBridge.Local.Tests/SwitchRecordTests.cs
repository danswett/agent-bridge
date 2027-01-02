using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

// #8398: the record of a measured switch, beside the install record. Its headline is the old host gone to the new one
// serving, as HostSwitcher times HostAway; a record that is missing, older, damaged or oversized is no measurement.
public sealed class SwitchRecordTests : IDisposable
{
    static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    readonly string root = Directory.CreateTempSubdirectory("host-switch-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    string Path_ => InstallStateFile.SwitchPath(root, "default")!;

    // The marks of one process (the supervisor's), at seconds from T0 on its monotonic clock.
    static SwitchMark At(double seconds, string run = "sup") => new(T0.AddSeconds(seconds), run, (long)(seconds * 1000));

    static SwitchEntry Switched(double proved, string result = "switched") => new SwitchEntry { Cause = "update", By = "supervisor", From = "0.1.4", To = "0.1.5", Result = result }
        .With(SwitchRecord.Asked, At(0)).With(SwitchRecord.Exited, At(0.4)).With(SwitchRecord.Started, At(0.4)).With(SwitchRecord.Proved, At(0.4 + proved));

    [Fact]
    public void The_headline_is_the_old_host_gone_to_the_new_one_proved_and_a_slow_switch_stays_switched_and_says_so()
    {
        var quick = SwitchRecord.Summarize(Switched(0.7));
        Assert.Equal((TimeSpan.FromSeconds(0.7), false), (quick.Away, quick.Slow));
        Assert.Equal("switch: host away 0.7 s (hand-over 0.4 of 3: ask->stop ?, stop->exit ?; exit->start 0.0, start->pipe ?, pipe->stores ?, start->proof 0.7 of 20; "
            + "relay ?; keepers ?/? by ?; sessions ?/?) 0.1.4 -> 0.1.5 cause=update by=supervisor layout=? arch=?", quick.Line);

        // d1 = c: proved after 19 s is inside the 20 s proof, so the switch stands, and the line says it was slow.
        var slow = SwitchRecord.Summarize(Switched(19));
        Assert.Equal((TimeSpan.FromSeconds(19), true), (slow.Away, slow.Slow));
        Assert.StartsWith("switch: host away 19.0 s, slow (over 5 s) (hand-over 0.4 of 3:", slow.Line);
        Assert.False(SwitchRecord.Summarize(Switched(HostSwitcher.AwayTarget.TotalSeconds)).Slow);

        // A failed proof is not "slow": the version that worked was started again, and that is what the line says.
        var returned = Switched(0, "returned") with { Marks = Switched(0).Marks.Where(m => m.Key != SwitchRecord.Proved).ToDictionary() };
        var failed = SwitchRecord.Summarize(returned.With(SwitchRecord.Returned, At(20.4)));
        Assert.Equal((null, false), (failed.Away, failed.Slow));
        Assert.StartsWith("switch: host away 20.0 s, failed: the version that worked was started again (", failed.Line);
    }

    // #9221 item 1: stores open at +2 s and the pipe at +3 s, wall clock only (marks of two processes): back at the pipe.
    [Fact]
    public void A_host_whose_stores_open_before_its_pipe_is_back_when_the_pipe_listens_on_the_wall_clock_alone()
    {
        var entry = new SwitchEntry().With(SwitchRecord.Exited, new(T0, "old")).With(SwitchRecord.Stores, new(T0.AddSeconds(2), "new"))
            .With(SwitchRecord.Pipe, new(T0.AddSeconds(3), "new"));

        Assert.Equal(SwitchRecord.Pipe, SwitchRecord.Back(entry));
        Assert.Equal(TimeSpan.FromSeconds(3), SwitchRecord.Summarize(entry).Away);
        Assert.Null(SwitchRecord.Back(entry with { Marks = entry.Marks.Where(m => m.Key != SwitchRecord.Pipe).ToDictionary() }));
    }

    [Fact]
    public void A_clock_set_back_between_two_processes_is_unknown_never_negative_and_one_process_is_timed_on_its_own_clock()
    {
        var back = new SwitchEntry().With(SwitchRecord.Exited, new(T0, "old")).With(SwitchRecord.Pipe, new(T0.AddSeconds(-3), "new", 1000))
            .With(SwitchRecord.Stores, new(T0.AddSeconds(-2), "new", 2000));

        Assert.Null(SwitchRecord.Summarize(back).Away);
        Assert.DoesNotContain("-", SwitchRecord.Summarize(back).Line.Replace("->", "").Replace("hand-over", ""));
        // Within one process the wall clock is not used at all: set forward 100 s in between, the phase is still its 2 s.
        var stepped = new SwitchEntry().With(SwitchRecord.Pipe, new(T0, "new", 1000)).With(SwitchRecord.Stores, new(T0.AddSeconds(100), "new", 3000));
        Assert.Equal(TimeSpan.FromSeconds(2), SwitchRecord.Between(stepped, SwitchRecord.Pipe, SwitchRecord.Stores));
        // A damaged record's monotonic marks that overflow are unknown, never a throw or a wrapped time.
        var wrapped = new SwitchEntry().With(SwitchRecord.Exited, new(T0, "r", long.MinValue)).With(SwitchRecord.Proved, new(T0, "r", long.MaxValue));
        Assert.Null(SwitchRecord.Summarize(wrapped).Away);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"cause\":\"update\",\"marks\":{}}")]
    [InlineData("{\"v\":1,\"cause\":\"update\"}")]
    [InlineData("{\"v\":0,\"cause\":\"update\",\"marks\":{\"exited\":{\"at\":\"2026-12-18T09:00:00Z\"}}}")]
    [InlineData("{\"v\":1,\"cause\":\"update\",\"marks\":null}")]
    [InlineData("{\"v\":1,\"cause\":\"update\",\"marks\":{\"exited\":null}}")]
    [InlineData("{\"v\":1,\"cause\":\"update\",\"marks\":{\"exited\":{\"run\":\"x\"}}}")]
    [InlineData("big")]
    public void A_missing_older_damaged_or_oversized_record_is_no_measurement_and_its_history_is_held_to_the_same(string? text)
    {
        if (text is not null)
        {
            var body = text == "big" ? "{\"v\":1,\"cause\":\"update\",\"marks\":{},\"pad\":\"" + new string('x', SwitchRecord.MaxBytes) + "\"}" : text;
            File.WriteAllText(Path_, body);
            File.WriteAllText(SwitchRecord.HistoryOf(Path_), text is "" or "not json" or "big" ? body : $"[{body}]");
        }

        Assert.Null(SwitchRecord.Read(Path_));
        Assert.Empty(SwitchRecord.History(Path_));
    }

    // #9293 item 3: Read refuses a record over 16 KiB, so Write never puts one over a good record.
    [Fact]
    public void A_record_too_large_to_be_read_is_never_written_over_the_one_there()
    {
        Assert.True(SwitchRecord.Write(Path_, Switched(0.7)));
        var huge = Switched(0.7) with { By = new string('x', SwitchRecord.MaxBytes) };

        Assert.False(SwitchRecord.Write(Path_, huge));
        Assert.False(SwitchRecord.Append(Path_, huge));
        Assert.Equal("supervisor", SwitchRecord.Read(Path_)!.By);
        Assert.Empty(SwitchRecord.History(Path_));
    }

    [Fact]
    public void The_history_keeps_the_last_fifty_switches_beside_the_record()
    {
        for (var i = 0; i < SwitchRecord.HistoryMax + 5; i++) { Assert.True(SwitchRecord.Append(Path_, Switched(0.7) with { Cause = $"n{i}" })); }

        var kept = SwitchRecord.History(Path_);
        Assert.Equal((SwitchRecord.HistoryMax, "n5", $"n{SwitchRecord.HistoryMax + 4}"), (kept.Count, kept[0].Cause, kept[^1].Cause));
        Assert.Equal(["host-switch.default.history.json"], Directory.GetFiles(root).Select(Path.GetFileName));
        Assert.Equal(SwitchRecord.Summarize(Switched(0.7) with { Cause = "n54" }).Line, SwitchRecord.Summarize(kept[^1]).Line);
    }

    [Fact]
    public void Overlapping_writes_each_publish_a_whole_record_and_leave_no_staging_file()
    {
        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => SwitchRecord.Write(Path_, Switched(0.7) with { Cause = $"n{i}" }));

        Assert.NotNull(SwitchRecord.Read(Path_));
        Assert.Equal(["host-switch.default.json"], Directory.GetFiles(root).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("default", true)]
    [InlineData("..\\elsewhere", false)]
    [InlineData("", false)]
    public void The_record_is_named_as_the_host_proof_is_one_per_profile_in_a_whole_root(string profile, bool named)
    {
        Assert.Equal(named, InstallStateFile.SwitchPath(root, profile) is not null);
        Assert.Null(InstallStateFile.SwitchPath("relative", "default"));
        Assert.Equal(Path.Combine(root, "host-switch.default.json"), InstallStateFile.SwitchPath(root, "default"));
    }
}
