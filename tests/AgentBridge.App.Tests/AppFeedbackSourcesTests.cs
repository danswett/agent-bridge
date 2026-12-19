using System.Security.Cryptography;
using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class AppFeedbackSourcesTests : IDisposable
{
    readonly string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "s3c-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(dir, true);

    string Settings => Path.Combine(dir, "settings.json");

    AppFeedbackSources Sources(Func<string, int, CancellationToken, Task<HistoryResult?>>? history = null) => new(
        () => AppFeedbackSources.Describe("1.2.3", "prerelease", []),
        dir, Settings, _ => Task.FromResult<AgentBridge.Local.AgentReadinessReport?>(null),
        history ?? ((_, _, _) => Task.FromResult<HistoryResult?>(null)));

    [Fact]
    public async Task A_complete_journal_keeps_the_rotated_file_first()
    {
        File.WriteAllText(Path.Combine(dir, "app.log.1"), "a\nb\n");
        File.WriteAllText(Path.Combine(dir, "app.log"), "c\nd\n");

        Assert.Equal(["a", "b", "c", "d"], await Sources().JournalTailAsync(4, default));
        Assert.Equal([FeedbackBundleSource.JournalOmitted], await Sources().JournalTailAsync(3, default));
    }

    [Fact]
    public async Task Windows_error_reports_of_our_programs_are_read_newest_first()
    {
        var archive = Directory.CreateDirectory(Path.Combine(dir, "ReportArchive")).FullName;
        void Report(string folder, string text) => File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(archive, folder)).FullName, "Report.wer"), text, System.Text.Encoding.Unicode);
        Report("AppCrash_AgentBridge.exe_old", FeedbackBundleTests.WerText(eventTime: 134101188000000000));
        Report("AppHang_agent-bridge-hos_new", FeedbackBundleTests.WerText("agent-bridge-host.exe", "AppHangB1", 134101189000000000));
        Report("AppCrash_notepad.exe_other", FeedbackBundleTests.WerText("notepad.exe"));
        Report("AppCrash_AgentBridge.exe_named", FeedbackBundleTests.WerText("AgentBridge.Imposter.exe"));
        Report("AppCrash_AgentBridge.exe_huge", FeedbackBundleTests.WerText(eventTime: 134101190000000000) + new string('x', 300 * 1024));
        var read = await new AppFeedbackSources(() => AppFeedbackSources.Describe("1.2.3", "prerelease", []), dir, Settings,
            _ => Task.FromResult<AgentBridge.Local.AgentReadinessReport?>(null), (_, _, _) => Task.FromResult<HistoryResult?>(null))
            { WerFolders = [archive, Path.Combine(dir, "missing")] }.WerRecordsAsync(10, default);

        Assert.Equal(["agent-bridge-host.exe", "AgentBridge.exe"], read!.Select(r => WerReport.Program(WerReport.Parse(r))));
        Assert.Null(await Sources().WerRecordsAsync(10, default));
        Assert.Null(await new AppFeedbackSources(() => AppFeedbackSources.Describe("1.2.3", "prerelease", []), dir, Settings,
            _ => Task.FromResult<AgentBridge.Local.AgentReadinessReport?>(null), (_, _, _) => Task.FromResult<HistoryResult?>(null))
            { WerFolders = [Path.Combine(dir, "missing")] }.WerRecordsAsync(10, default));
    }

    [Fact]
    public async Task A_report_of_ours_that_cannot_be_read_is_unavailable_not_zero()
    {
        var archive = Directory.CreateDirectory(Path.Combine(dir, "ReportArchive")).FullName;
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(archive, "AppCrash_AgentBridge.exe_locked")).FullName, "Report.wer");
        File.WriteAllText(path, FeedbackBundleTests.WerText(), System.Text.Encoding.Unicode);
        Directory.CreateDirectory(Path.Combine(archive, "AppCrash_AgentBridge.exe_nofile"));
        var sources = new AppFeedbackSources(() => AppFeedbackSources.Describe("1.2.3", "prerelease", []), dir, Settings,
            _ => Task.FromResult<AgentBridge.Local.AgentReadinessReport?>(null), (_, _, _) => Task.FromResult<HistoryResult?>(null))
            { WerFolders = [archive] };

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(await sources.WerRecordsAsync(10, default));
        }
        Assert.Single((await sources.WerRecordsAsync(10, default))!);
    }

    [Fact]
    public async Task Event_log_entries_about_our_programs_are_kept_newest_first_and_the_live_log_reads()
    {
        AppFeedbackSources With(Func<string, int, CancellationToken, IReadOnlyList<string>?> log) => new(() => AppFeedbackSources.Describe("1.2.3", "prerelease", []), dir, Settings,
            _ => Task.FromResult<AgentBridge.Local.AgentReadinessReport?>(null), (_, _, _) => Task.FromResult<HistoryResult?>(null)) { EventLog = log };
        var asked = "";
        var read = await With((q, max, _) => { asked = q; return [FeedbackBundleTests.AppError("notepad.exe"), FeedbackBundleTests.RuntimeError(), "<x", FeedbackBundleTests.AppError("agent-bridge-host.exe"), FeedbackBundleTests.AppError()]; })
            .EventLogRecordsAsync(2, default);

        Assert.Equal(EventLogReport.Query, asked);
        Assert.Equal([FeedbackBundleTests.RuntimeError(), FeedbackBundleTests.AppError("agent-bridge-host.exe")], read);
        Assert.Null(await With((_, _, _) => null).EventLogRecordsAsync(10, default));
        Assert.Null(await Sources().EventLogRecordsAsync(10, default));

        var live = WindowsEventLog.Read(EventLogReport.Query, 5, default);
        if (!OperatingSystem.IsWindows()) { Assert.Null(live); return; }
        Assert.NotNull(live);
        Assert.All(live, x => Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ ", EventLogReport.Fields(x)));
    }

    [Fact]
    public async Task A_report_of_ours_that_cannot_be_read_beside_one_that_can_marks_the_records_partial()
    {
        var archive = Directory.CreateDirectory(Path.Combine(dir, "ReportArchive")).FullName;
        string Report(string folder) { var p = Path.Combine(Directory.CreateDirectory(Path.Combine(archive, folder)).FullName, "Report.wer"); File.WriteAllText(p, FeedbackBundleTests.WerText(), System.Text.Encoding.Unicode); return p; }
        var locked = Report("AppCrash_AgentBridge.exe_locked");
        Report("AppCrash_AgentBridge.exe_readable");
        var sources = new AppFeedbackSources(() => AppFeedbackSources.Describe("1.2.3", "prerelease", []), dir, Settings,
            _ => Task.FromResult<AgentBridge.Local.AgentReadinessReport?>(null), (_, _, _) => Task.FromResult<HistoryResult?>(null))
            { WerFolders = [archive] };

        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var read = (await sources.WerRecordsAsync(10, default))!;
            Assert.Equal(2, read.Count);
            Assert.Equal(FeedbackBundleSource.WerUnreadable, read[^1]);
        }
        Assert.DoesNotContain(FeedbackBundleSource.WerUnreadable, (await sources.WerRecordsAsync(10, default))!);
    }

    [Fact]
    public async Task The_update_and_host_logs_read_their_newest_whole_lines()
    {
        var update = Path.Combine(dir, "velopack_AgentBridgeApp.log");
        var host = Path.Combine(dir, "host.log");
        File.WriteAllText(update, "\uFEFF[update:1] [07:11:42] [INFO] a\r\n\r\n[update:1] [07:11:43] [INFO] b\r\n[update:1] [07:11:44] [INFO] still be");
        // Longer than the part read: the first piece read starts inside a line, so it is left out.
        File.WriteAllText(host, string.Concat(Enumerable.Range(0, 30000).Select(i => $"2026-12-15 10:31:08 line {i:00000}\n")));
        var sources = new AppFeedbackSources(() => AppFeedbackSources.Describe("1.2.3", "prerelease", []), dir, Settings,
            _ => Task.FromResult<AgentBridge.Local.AgentReadinessReport?>(null), (_, _, _) => Task.FromResult<HistoryResult?>(null))
            { UpdateLogFile = update, HostLogFile = host };

        var updates = (await sources.UpdateLogAsync(default))!;
        Assert.Equal(["[update:1] [07:11:42] [INFO] a", "[update:1] [07:11:43] [INFO] b"], updates.Lines);
        Assert.False(updates.StartsInside);
        var hosts = (await sources.HostLogAsync(default))!;
        Assert.True(hosts.StartsInside);
        Assert.All(hosts.Lines, l => Assert.Matches(@"^2026-12-15 10:31:08 line \d{5}$", l));
        Assert.Equal("2026-12-15 10:31:08 line 29999", hosts.Lines[^1]);
        Assert.InRange(hosts.Lines.Count, 2, 30000 - 1);
        Assert.Null(await Sources().UpdateLogAsync(default));
        Assert.Null(await new AppFeedbackSources(() => AppFeedbackSources.Describe("1.2.3", "prerelease", []), dir, Settings,
            _ => Task.FromResult<AgentBridge.Local.AgentReadinessReport?>(null), (_, _, _) => Task.FromResult<HistoryResult?>(null))
            { HostLogFile = Path.Combine(dir, "missing", "host.log") }.HostLogAsync(default));
    }

    [Fact]
    public async Task A_missing_journal_is_empty()
    {
        Assert.Empty(await Sources().JournalTailAsync(200, default));
        Assert.Empty(await Sources().CrashRecordsAsync(5, default));
    }

    [Fact]
    public async Task A_journal_the_app_still_has_open_can_be_read()
    {
        using var writer = new FileStream(Path.Combine(dir, "app.log"), FileMode.Create, FileAccess.Write, FileShare.Read);
        writer.Write("one\ntwo\n"u8);
        writer.Flush();

        Assert.Equal(["one", "two"], await Sources().JournalTailAsync(10, default));
    }

    [Fact]
    public async Task A_journal_over_the_line_bound_is_omitted()
    {
        File.WriteAllText(Path.Combine(dir, "app.log"), string.Concat(Enumerable.Range(0, 100_000).Select(i => $"line {i}\n")));

        var tail = await Sources().JournalTailAsync(3, default);

        Assert.Equal([FeedbackBundleSource.JournalOmitted], tail);
    }

    static readonly DateTimeOffset At = new(2026, 11, 8, 10, 0, 0, TimeSpan.FromHours(-8));

    static string Line(int secondsFromAt, string text) => $"{At.AddSeconds(secondsFromAt):O} {text}\n";

    [Fact]
    public async Task The_log_window_keeps_the_entries_from_a_minute_before_to_ten_seconds_after_with_their_continuations()
    {
        File.WriteAllText(Path.Combine(dir, "app.log.1"), Line(-120, "too old") + Line(-60, "first kept") + "  continued\n");
        File.WriteAllText(Path.Combine(dir, "app.log"),
            Line(-5, "UI hang: the last UI state, 2 s before the freeze was seen: Settings") + Line(10, "last kept") + Line(11, "too late") + "  late continuation\n" + "2026-11-08T10:00:00 being writ");

        var window = (await Sources().LogWindowAsync(At, false, default))!;

        Assert.Equal([Line(-60, "first kept").TrimEnd(), "  continued", Line(-5, "UI hang: the last UI state, 2 s before the freeze was seen: Settings").TrimEnd(), Line(10, "last kept").TrimEnd()], window.Lines);
        Assert.Equal("UI hang: the last UI state, 2 s before the freeze was seen: Settings", window.LastState);
    }

    [Fact]
    public async Task The_log_window_keeps_at_most_the_newest_200_lines_and_the_newest_last_state_outside_it()
    {
        File.WriteAllText(Path.Combine(dir, "app.log"),
            Line(-600, "UI hang: the last UI state: none was recorded (no ping was ever answered)") + Line(-300, "UI hang: the last UI state, 1 s before the freeze was seen: Chat")
            + string.Concat(Enumerable.Range(0, 300).Select(i => Line(-30, $"line {i}"))));

        var window = (await Sources().LogWindowAsync(At, false, default))!;

        Assert.Equal(FeedbackLimits.MaxJournalLines, window.Lines.Count);
        Assert.EndsWith("line 100", window.Lines[0]);
        Assert.EndsWith("line 299", window.Lines[^1]);
        Assert.Equal("UI hang: the last UI state, 1 s before the freeze was seen: Chat", window.LastState);
    }

    [Fact]
    public async Task The_wide_log_window_reaches_before_the_minute_and_keeps_at_most_the_newest_2000_lines()
    {
        File.WriteAllText(Path.Combine(dir, "app.log.1"), Line(-3600, "an hour ago"));
        File.WriteAllText(Path.Combine(dir, "app.log"), Line(-600, "ten minutes ago") + Line(11, "too late"));

        Assert.Equal([Line(-3600, "an hour ago").TrimEnd(), Line(-600, "ten minutes ago").TrimEnd()], (await Sources().LogWindowAsync(At, true, default))!.Lines);

        File.WriteAllText(Path.Combine(dir, "app.log"), string.Concat(Enumerable.Range(0, 2500).Select(i => Line(-900, $"line {i}"))));
        var wide = (await Sources().LogWindowAsync(At, true, default))!;
        Assert.Equal(FeedbackLimits.MaxAdditionalLogLines, wide.Lines.Count);
        Assert.EndsWith("line 500", wide.Lines[0]);
    }

    [Fact]
    public async Task A_credential_entry_and_its_continuations_are_masked_in_place()
    {
        File.WriteAllText(Path.Combine(dir, "app.log.1"), Line(-61, "password=") + Line(-50, "UI hang: the last UI state, 1 s before the freeze was seen: token=MapleBoat7!"));
        File.WriteAllText(Path.Combine(dir, "app.log"), Line(-40, "token:") + "  MapleBoat8!\n" + Line(-35, "MapleBoat9!") + Line(-30, "relay connected"));

        var window = (await Sources().LogWindowAsync(At, false, default))!;

        Assert.Equal([FeedbackBundleSource.LineMasked, FeedbackBundleSource.LineMasked, FeedbackBundleSource.LineMasked, Line(-30, "relay connected").TrimEnd()], window.Lines);
        Assert.Equal(FeedbackBundleSource.LineMasked, window.LastState);
    }

    [Fact]
    public async Task A_bare_value_logged_as_the_entry_after_its_name_is_masked_even_when_the_name_is_outside_the_window()
    {
        File.WriteAllText(Path.Combine(dir, "app.log.1"), Line(-61, "password:"));
        File.WriteAllText(Path.Combine(dir, "app.log"), Line(-59, "tulip-harbor-91") + Line(-50, "api key") + Line(-49, "UI hang: the last UI state, 1 s before the freeze was seen: tulip-harbor-92") + Line(-30, "relay connected"));

        var window = (await Sources().LogWindowAsync(At, false, default))!;

        Assert.Equal([FeedbackBundleSource.LineMasked, FeedbackBundleSource.LineMasked, FeedbackBundleSource.LineMasked, Line(-30, "relay connected").TrimEnd()], window.Lines);
        Assert.Equal(FeedbackBundleSource.LineMasked, window.LastState);
    }

    [Fact]
    public async Task A_credential_in_a_real_log_window_is_not_sent_but_the_rest_of_the_log_is()
    {
        var now = DateTimeOffset.Now;
        string L(int s, string t) => $"{now.AddSeconds(s):O} {t}\n";
        File.WriteAllText(Path.Combine(dir, "app.log"), L(-20, "relay connected") + L(-10, "password=") + "MapleBoat7!\n" + L(-9, "relay retried") + L(-5, @"opened C:\Users\alice\repos\x"));

        var result = await new FeedbackBundleSource(Sources(), () => now, null, ["alice"]).GatherAsync(new FeedbackRequest(), null, default);
        var bundle = Assert.IsType<FeedbackGatherResult.Ready>(result).Bundle;

        Assert.Contains("relay connected", bundle.Text);
        Assert.Contains("opened <path>", bundle.Text);
        Assert.DoesNotContain("relay retried", bundle.Text);
        Assert.Contains(FeedbackBundleSource.LineMasked, bundle.Text);
        Assert.DoesNotContain("MapleBoat", bundle.Text);
        Assert.DoesNotContain("alice", bundle.Text);
    }

    [Fact]
    public async Task Journal_files_too_large_to_scan_are_omitted_instead_of_tailed()
    {
        File.WriteAllText(Path.Combine(dir, "app.log"), new string('a', 4 * 1024 * 1024 + 1));
        Assert.Equal([FeedbackBundleSource.JournalOmitted], await Sources().JournalTailAsync(200, default));
    }

    [Fact]
    public async Task Crash_records_keep_their_stack_lines_and_come_newest_first()
    {
        File.WriteAllText(Path.Combine(dir, "crash.log"),
            "2026-11-01T10:00:00.0000000-07:00 System.Exception: first\n   at A()\n" +
            "2026-11-02T10:00:00.0000000-07:00 System.Exception: second\n   at B()\n   at C()\n" +
            "2026-11-03T10:00:00.0000000-07:00 System.Exception: third\n");

        var records = await Sources().CrashRecordsAsync(3, default);

        Assert.Equal(3, records.Count);
        Assert.Contains("third", records[0]);
        Assert.Contains("second", records[1]);
        Assert.Contains("at C()", records[1]);
        var newest = await Sources().CrashRecordsAsync(2, default);
        Assert.Equal(2, newest.Count);
        Assert.Contains("third", newest[0]);
    }

    [Fact]
    public async Task A_large_crash_log_preserves_complete_records_before_selection()
    {
        var old = "2026-10-01T10:00:00.0000000-07:00 System.Exception: old\n" + string.Concat(Enumerable.Repeat("   at Old.Frame()\n", 20_000));
        File.WriteAllText(Path.Combine(dir, "crash.log"), old + "2026-11-03T10:00:00.0000000-07:00 System.Exception: new\n   at New()\n");

        var records = await Sources().CrashRecordsAsync(5, default);

        Assert.Equal(2, records.Count);
        Assert.Contains("new", records[0]);
        Assert.Contains("old", records[1]);
        Assert.Contains("at Old.Frame()", records[1]);
    }

    [Fact]
    public async Task Crash_files_too_large_to_scan_are_omitted_instead_of_tailed()
    {
        File.WriteAllText(Path.Combine(dir, "crash.log"), new string('a', 4 * 1024 * 1024 + 1));
        Assert.Equal([FeedbackBundleSource.CrashOmitted], await Sources().CrashRecordsAsync(5, default));
    }

    [Fact]
    public async Task Crash_records_that_name_a_credential_are_still_read_for_their_closed_fields()
    {
        File.WriteAllText(Path.Combine(dir, "crash.log"),
            "2026-11-01T10:00:00.0000000-07:00 System.OperationCanceledException 0x8013153B\n   at AgentBridge.App.Probe.Wait(CancellationToken ct)\n" +
            "2026-11-02T10:00:00.0000000-07:00 MapleBoat7!\n");
        var records = await Sources().CrashRecordsAsync(5, default);
        Assert.Equal(2, records.Count);
        Assert.Equal("2026-11-01T17:00:00Z\nSystem.OperationCanceledException 0x8013153B\n  at AgentBridge.App.Probe.Wait", FeedbackBundleSource.CrashFields(records[1]));
    }

    [Fact]
    public async Task Incomplete_or_invalid_log_files_are_omitted()
    {
        File.WriteAllText(Path.Combine(dir, "app.log"), "partially written");
        Assert.Equal([FeedbackBundleSource.JournalOmitted], await Sources().JournalTailAsync(200, default));
        File.WriteAllBytes(Path.Combine(dir, "app.log"), [0xff, 0x0a]);
        Assert.Equal([FeedbackBundleSource.JournalOmitted], await Sources().JournalTailAsync(200, default));
        File.WriteAllText(Path.Combine(dir, "crash.log"), "2026-11-01T10:00:00.0000000-07:00 partial");
        Assert.Equal([FeedbackBundleSource.CrashOmitted], await Sources().CrashRecordsAsync(5, default));
    }

    [Fact]
    public async Task Config_has_the_settings_scalars_and_the_update_channel()
    {
        File.WriteAllText(Settings, "{\"toasts\":true,\"relay\":\"https://r\",\"nested\":{\"x\":1},\"prereleases\":false}");

        var config = await Sources().ConfigAsync(default);

        Assert.Equal("True", config["toasts"]);
        Assert.Equal("stable", config["updateChannel"]);
        Assert.False(config.ContainsKey("nested"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{not json")]
    [InlineData("[1,2]")]
    public async Task Config_from_a_missing_or_malformed_file_is_empty(string? content)
    {
        if (content is not null) { File.WriteAllText(Settings, content); }

        Assert.Empty(await Sources().ConfigAsync(default));
    }

    [Fact]
    public async Task An_unknown_session_gives_null_and_an_unreadable_one_throws()
    {
        Assert.Null(await Sources(History(HistoryResult.Gone)).SessionTurnsAsync("s", 20, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sources(History(HistoryResult.NotAvailable("no"))).SessionTurnsAsync("s", 20, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sources().SessionTurnsAsync("s", 20, default));
    }

    [Fact]
    public async Task Complete_session_turns_are_prompts_and_responses_and_overflow_is_omitted()
    {
        var at = DateTimeOffset.UnixEpoch;
        var turns = Enumerable.Range(0, 3).Select(i => new HistoryTurn
        {
            Id = $"t{i}", At = at,
            Prompt = new HistoryPrompt { Text = $"q{i}", From = UserMessageFrom.Person },
            Parts = [
                new HistoryPart { Id = $"r{i}", Kind = HistoryPartKind.Response, At = at, Text = $"a{i}" },
                new HistoryPart { Id = $"x{i}", Kind = HistoryPartKind.Reasoning, At = at, Text = "thinking" }],
        }).ToList();

        var source = Sources(History(new HistoryResult { Turns = turns, Start = new HistoryStart() }));
        var result = await source.SessionTurnsAsync("s", 6, default);

        Assert.Equal([("user", "q0"), ("assistant", "a0"), ("user", "q1"), ("assistant", "a1"), ("user", "q2"), ("assistant", "a2")], result!.Select(t => (t.Role, t.Text)));
        Assert.Equal(FeedbackBundleSource.TurnsOmitted, Assert.Single((await source.SessionTurnsAsync("s", 3, default))!).Text);
    }

    [Fact]
    public async Task A_sensitive_name_before_the_session_tail_omits_all_requested_turns()
    {
        var turns = Enumerable.Range(0, 3).Select(i => new HistoryTurn
        {
            Id = $"t{i}", At = DateTimeOffset.UnixEpoch,
            Prompt = new HistoryPrompt { Text = i == 0 ? "password=" : "connected", From = UserMessageFrom.Person },
            Parts = [new HistoryPart { Id = $"r{i}", Kind = HistoryPartKind.Response, At = DateTimeOffset.UnixEpoch, Text = i == 0 ? "MapleBoat7!" : "ok" }],
        }).ToList();
        var result = await Sources(History(new HistoryResult { Turns = turns, Start = new HistoryStart() })).SessionTurnsAsync("s", 6, default);
        Assert.Equal(FeedbackBundleSource.TurnsOmitted, Assert.Single(result!).Text);
    }

    [Fact]
    public async Task Incomplete_history_and_any_truncated_or_unreadable_part_omit_the_whole_session()
    {
        var at = DateTimeOffset.UnixEpoch;
        var part = new HistoryPart { Id = "r", Kind = HistoryPartKind.Response, At = at, Text = "MapleBoat7!" };
        var turn = new HistoryTurn { Id = "t", At = at, Prompt = new HistoryPrompt { Text = "safe" }, Parts = [part] };
        var complete = new HistoryResult { Turns = [turn], Start = new HistoryStart() };
        var incomplete = new[]
        {
            complete with { Partial = true },
            complete with { Before = "older", Start = null },
            complete with { Start = new HistoryStart { Limited = true } },
            complete with { Start = null },
            complete with { Turns = [turn with { Unreadable = true }] },
            complete with { Turns = [turn with { Truncated = true }] },
            complete with { Turns = [turn with { PartsMore = 1 }] },
            complete with { Turns = [turn with { Prompt = turn.Prompt! with { Truncated = true } }] },
            complete with { Turns = [turn with { Parts = [part with { Truncated = true }] }] },
            complete with { Turns = [turn with { Parts = [part with { Kind = HistoryPartKind.Unknown }] }] },
            complete with { Turns = [turn with { Parts = [part with { Text = null }] }] },
        };
        foreach (var page in incomplete)
        {
            var result = await Sources(History(page)).SessionTurnsAsync("s", 20, default);
            Assert.Equal(FeedbackBundleSource.TurnsOmitted, Assert.Single(result!).Text);
        }
    }

    [Fact]
    public async Task Sensitive_text_in_a_non_response_part_omits_all_session_turns()
    {
        var at = DateTimeOffset.UnixEpoch;
        var turn = new HistoryTurn { Id = "t", At = at, Prompt = new HistoryPrompt { Text = "safe" },
            Parts = [new HistoryPart { Id = "r", Kind = HistoryPartKind.Reasoning, At = at, Text = "password=" },
                new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, At = at, Text = "MapleBoat7!" }] };
        var result = await Sources(History(new HistoryResult { Turns = [turn], Start = new HistoryStart() })).SessionTurnsAsync("s", 20, default);
        Assert.Equal(FeedbackBundleSource.TurnsOmitted, Assert.Single(result!).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Truncated_host_text_without_its_credential_name_is_not_previewed(bool prompt)
    {
        var at = DateTimeOffset.UnixEpoch;
        var tail = "MapleBoat7!" + new string(' ', 16_372);
        var turn = new HistoryTurn
        {
            Id = "t", At = at,
            Prompt = new HistoryPrompt { Text = prompt ? tail : "safe", Truncated = prompt },
            Parts = [new HistoryPart { Id = "r", Kind = HistoryPartKind.Response, At = at, Text = prompt ? "safe" : tail, Truncated = !prompt }],
        };
        var source = Sources(History(new HistoryResult { Turns = [turn], Start = new HistoryStart() }));
        var gathered = await new FeedbackBundleSource(source).GatherAsync(new FeedbackRequest { SessionTurnsFor = "s" }, null, default);
        var bundle = Assert.IsType<FeedbackGatherResult.Ready>(gathered).Bundle;
        Assert.Contains(FeedbackBundleSource.TurnsOmitted, bundle.Text);
        Assert.DoesNotContain("MapleBoat7!", bundle.Text);
    }

    static Func<string, int, CancellationToken, Task<HistoryResult?>> History(HistoryResult r) => (_, _, _) => Task.FromResult<HistoryResult?>(r);
}

public sealed class FeedbackSenderFactoryTests
{
    static AppPreferences Ready() => new()
    {
        FeedbackKeyId = "beta-v1",
        FeedbackPublicKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
    };

    static FeedbackSenderFactory Factory(AppPreferences prefs, RelayClient? relay) => new(() => prefs, () => relay, new HttpClient());

    // The owner's ruling of Dec 14 (docs/feedback-custody.md): a default install sends with the compiled production key, so only the
    // relay decides now (none here).
    [Fact]
    public void A_default_install_sends_with_the_compiled_production_key()
    {
        var f = Factory(new AppPreferences(), null);

        Assert.Equal(FeedbackAvailability.NoRelay, f.Availability);
        Assert.NotNull(FeedbackRecipient.TryParse(FeedbackSenderFactory.ProductionKeyId, FeedbackSenderFactory.ProductionPublicKey));
    }

    [Fact]
    public void Turning_upload_off_wins_over_everything_else()
    {
        Assert.Equal(FeedbackAvailability.UploadOff, Factory(Ready() with { FeedbackUpload = false }, null).Availability);
    }

    [Fact]
    public void A_bad_key_is_the_same_as_no_key()
    {
        Assert.Equal(FeedbackAvailability.NoRecipientKey, Factory(Ready() with { FeedbackPublicKey = "short" }, null).Availability);
    }

    [Fact]
    public void The_staging_override_needs_both_the_id_and_the_key()
    {
        // Half an override is no override: the compiled production key is used, so only the relay decides (none here).
        Assert.Equal(FeedbackAvailability.NoRelay, Factory(Ready() with { FeedbackKeyId = null }, null).Availability);
        Assert.Equal(FeedbackAvailability.NoRelay, Factory(Ready() with { FeedbackPublicKey = null }, null).Availability);
    }

    [Fact]
    public void A_key_without_a_relay_connection_is_unavailable()
    {
        Assert.Equal(FeedbackAvailability.NoRelay, Factory(Ready(), null).Availability);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_relay_that_takes_no_feedback_is_unavailable_and_one_that_does_gives_a_sender()
    {
        await using var off = await TestRelay.StartAsync();
        var offClient = await off.ConnectAsync(off.TokenFor(1, "octo"), "phone", "pwa");
        await using var on = await TestRelay.StartAsync(o => o.Feedback.Backend = "local");
        var onClient = await on.ConnectAsync(on.TokenFor(1, "octo"), "phone", "pwa");

        Assert.Equal(FeedbackAvailability.RelayNotAccepting, Factory(Ready(), offClient.Relay).Availability);
        var f = Factory(Ready(), onClient.Relay);
        Assert.Equal(FeedbackAvailability.Available, f.Availability);
        Assert.NotNull(f.TryCreate());
    }

    // What a default install actually uploads (owner ruling, Dec 14): an envelope sealed to the compiled production key id; a whole
    // staging override still wins and seals to its own.
    [Theory]
    [InlineData(false, FeedbackSenderFactory.ProductionKeyId)]
    [InlineData(true, "beta-v1")]
    [Trait("Category", "Network")]
    public async Task A_send_seals_to_the_production_key_unless_a_whole_staging_override_is_set(bool staging, string keyId)
    {
        await using var relay = await TestRelay.StartAsync(o => o.Feedback.Backend = "local");
        var phone = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "phone", "pwa");
        using var http = BlobHttp.CreateClient();
        var sender = new FeedbackSenderFactory(() => staging ? Ready() : new AppPreferences(), () => phone.Relay, http).TryCreate()!;

        var sent = await sender.SendAsync(new FeedbackBundle("{}"u8.ToArray(), RandomNumberGenerator.GetBytes(16), DateTimeOffset.UnixEpoch, []), default);

        Assert.IsType<FeedbackSendResult.Sent>(sent);
        var stored = Assert.Single(((AgentBridge.Relay.LocalFeedbackSink)Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<AgentBridge.Relay.FeedbackService>(relay.App.Services).Sink!).Stored);
        Assert.Equal(keyId, AgentBridge.FeedbackEnvelope.FeedbackEnvelopeV1.Parse(stored.Value).KeyId);
    }
}
