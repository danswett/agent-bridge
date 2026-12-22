using AgentBridge.Host.Lite;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class LaneScreensTests
{
    readonly FakeTimeProvider clock = new();
    (bool? Idle, bool? Empty) value = (true, true);
    Exception? failure;
    int reads;

    LaneScreens Create() => new((_, _) =>
    {
        reads++;
        return failure is null ? Task.FromResult(value) : Task.FromException<(bool? Idle, bool? Empty)>(failure);
    }, clock);

    [Fact]
    public async Task A_session_never_read_is_unknown_and_a_fresh_read_is_returned_until_it_is_older_than_three_seconds()
    {
        var screens = Create();
        Assert.Equal((null, null), screens.Get("t"));
        await screens.RefreshAsync("t");
        Assert.Equal((true, true), screens.Get("t"));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal((true, true), screens.Get("t"));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal((null, null), screens.Get("t"));
        Assert.Equal((null, null), screens.Get("other"));
    }

    [Fact]
    public async Task A_failed_read_makes_the_session_unknown_even_after_a_good_one()
    {
        var screens = Create();
        await screens.RefreshAsync("t");
        failure = new IOException("gone");
        await screens.RefreshAsync("t");
        Assert.Equal((null, null), screens.Get("t"));
        failure = null;
        await screens.RefreshAsync("t");
        Assert.Equal((true, true), screens.Get("t"));
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task A_cancelled_read_propagates_and_leaves_the_earlier_snapshot_to_age_out()
    {
        var screens = Create();
        await screens.RefreshAsync("t");
        failure = new OperationCanceledException();
        await Assert.ThrowsAsync<OperationCanceledException>(() => screens.RefreshAsync("t"));
        Assert.Equal((true, true), screens.Get("t"));
    }

    [Theory]
    [InlineData("pid")]
    [InlineData("start")]
    [InlineData("undated")]
    [InlineData("missing")]
    [InlineData("during-read")]
    public async Task Resuming_the_same_session_cannot_publish_the_previous_process_screen_proof(string change)
    {
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1) with { ProcessId = 100 }] };
        var id = source.Sessions[0].Id;
        SessionProcess? binding = new(100, clock.GetUtcNow());
        source.Binding = _ => binding;
        var read = new TaskCompletionSource<ConsoleScreen>(TaskCreationOptions.RunContinuationsAsynchronously);
        var screens = LaneScreens.Create(source, new Screen(() => read.Task), clock);
        var original = binding;
        var refreshing = screens.RefreshAsync(id);
        if (change != "during-read")
        {
            read.SetResult(new(Box, null));
            await refreshing;
            Assert.NotNull(screens.Proof(id, binding));
        }
        clock.Advance(TimeSpan.FromMilliseconds(1));
        binding = change switch
        {
            "pid" => new(101, binding.StartedAt),
            "undated" => new(100, null),
            "missing" => null,
            _ => new(100, clock.GetUtcNow()),
        };
        if (change == "during-read")
        {
            read.SetResult(new(Box, null));
            await refreshing;
        }
        Assert.Null(screens.Proof(id, binding));
        Assert.Null(screens.Proof(id, original));
        if (binding is { StartedAt: not null })
        {
            source.Sessions[0] = source.Sessions[0] with { ProcessId = binding.Id };
            await screens.RefreshAsync(id);
            Assert.NotNull(screens.Proof(id, binding));
            Assert.Null(screens.Proof(id, original));
        }
        else
        {
            await screens.RefreshAsync(id);
            Assert.Null(screens.Proof(id, binding));
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_failed_console_read_logs_its_closed_cause_never_the_injectors_words(bool threw)
    {
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1) with { ProcessId = 100 }] };
        source.Binding = _ => new(100, clock.GetUtcNow());
        var lines = new List<string>();
        var screens = LaneScreens.Create(source, new Screen(() => threw ? throw new IOException("C:\\Users\\someone\\pipe")
            : Task.FromResult(new ConsoleScreen(null, AgentBridge.Host.Delivery.Windows.WorkerInjector.Explain("output", 1450)))), clock, lines.Add);
        await screens.RefreshAsync(source.Sessions[0].Id);
        var line = Assert.Single(lines);
        Assert.EndsWith(threw ? "footer=unreadable error=IOException" : "footer=unreadable problem=screen-failed code=1450", line);
        Assert.DoesNotContain("someone", line);
        Assert.Equal(" problem=inbox-owned", LaneScreens.Problem(AgentBridge.Host.InboxOwnedConsoleFence.Refusal));
        Assert.Equal(" problem=other", LaneScreens.Problem("words no one wrote here"));
        // #7784 review (QqX): a failed read with no problem text still names a closed cause.
        Assert.Equal(" problem=other", LaneScreens.Problem(null));
        Assert.Equal(" problem=other", LaneScreens.Problem("  "));
    }

    sealed class Screen(Func<Task<ConsoleScreen>> read) : IConsoleInjector
    {
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) => read();
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("screen proof never types");
    }

    static readonly string[] Box = ["\u25CF Done.", "", "\u257B\u2584\u2584\u2584\u2584\u2584\u2584\u2584\u2584", "\u2503", "\u2579\u2580\u2580\u2580\u2580\u2580\u2580\u2580\u2580",
        " \u2190 open sidebar \u00B7 Interactive \u00B7 Allow All \u00B7 / commands \u00B7 ? help \u00B7 tab next tab"];
    static readonly string[] Draft = [Box[0], Box[1], Box[2], "\u2503 half a thought", Box[4], " Interactive \u00B7 Allow All \u00B7 @ files \u00B7 # issues"];
    static readonly string[] Working = [Box[0], Box[1], Box[2], "\u2503", Box[4], " \u25D0 Working esc interrupt \u00B7 ctrl+q enqueue"];

    [Theory]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public void Other_adapters_require_positive_idle_and_empty_evidence_without_treating_unknown_as_a_draft(AgentKind agent)
    {
        string[] Rows(string text) => agent == AgentKind.Claude
            ? [new('\u2500', 60), "> " + text, new('\u2500', 60)]
            : ["\u203A " + text, "", text.Length == 0 ? "? for shortcuts" : "model"];
        var session = new Session { Id = "t", Agent = agent, Status = SessionStatus.Idle,
            StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new() };
        Assert.Equal((true, true), LaneScreens.Map(session, Rows("")));
        Assert.Equal((false, true), LaneScreens.Map(session with { Status = SessionStatus.Working }, Rows("")));
        Assert.Equal((true, false), LaneScreens.Map(session, Rows("private draft")));
        Assert.Equal((null, null), LaneScreens.Map(session, ["Enter to confirm"]));
    }

    // #5922: a stale Idle snapshot is not readiness while the screen still shows a turn's footer; under a dialog the box is
    // not found at all, so readiness stays unknown rather than busy.
    [Theory]
    [InlineData(AgentKind.Claude, " · esc to interrupt")]
    [InlineData(AgentKind.Claude, " · ctrl+c to interrupt")]
    [InlineData(AgentKind.Codex, " · esc to stop")]
    [InlineData(AgentKind.Codex, " · esc to interrupt")]
    public void A_stale_idle_claude_or_codex_screen_still_showing_a_turn_is_busy(AgentKind agent, string footer)
    {
        var session = new Session { Id = "t", Agent = agent, Status = SessionStatus.Idle,
            StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new() };
        string[] rows = agent == AgentKind.Claude ? [new('\u2500', 60), "> ", new('\u2500', 60), "  auto mode on" + footer]
            : ["\u203A ", "", "? for shortcuts" + footer];
        Assert.Equal((true, true), LaneScreens.Map(session, [.. rows.SkipLast(1), rows[^1][..^footer.Length]]));
        Assert.Equal((false, true), LaneScreens.Map(session, rows));
        Assert.Equal((null, null), LaneScreens.Map(session, [.. rows, agent == AgentKind.Claude ? "Esc to cancel" : "Press enter to confirm"]));
    }

    [Fact]
    public void The_screen_is_empty_only_for_the_main_box_without_a_draft_and_idle_only_when_no_turn_runs()
    {
        var idle = new Session { Id = "t", Agent = AgentKind.Copilot, Status = SessionStatus.Idle,
            StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new() };
        Assert.Equal((true, true), LaneScreens.Map(idle, Box));
        Assert.Equal((false, true), LaneScreens.Map(idle with { Status = SessionStatus.Working }, Box));
        Assert.Equal((true, false), LaneScreens.Map(idle, Draft));
        Assert.Equal((false, null), LaneScreens.Map(idle, Working));
        Assert.Equal((null, null), LaneScreens.Map(idle, ["nothing here"]));
    }

    [Fact]
    public void An_unknown_footer_names_the_row_that_kept_the_box_from_reading_as_copilots_own()
    {
        Assert.Equal("idle", LaneScreens.CopilotFooter(Box));
        Assert.Equal("unknown anchor=notFooter", LaneScreens.CopilotFooter([.. Box[..^1], " \u25B8 src/notes.md"]));
        Assert.Equal("unknown anchor=blankFooter", LaneScreens.CopilotFooter([.. Box[..^1], " "]));
        Assert.Equal("unknown anchor=noFooterRow", LaneScreens.CopilotFooter(Box[..^1]));
        Assert.Equal("unknown anchor=rowsBelow", LaneScreens.CopilotFooter([.. Box, " a notice"]));
        Assert.Equal("unknown", LaneScreens.CopilotFooter(["nothing here"]));
    }

    [Fact]
    public void Deferral_logs_are_closed_readings_and_keep_the_minute_budget_across_recovery_and_reason_changes()
    {
        var lines = new List<string>();
        var log = new SubmitDeferralLog(clock, lines.Add);
        log.Note("t", false, true, "turn");
        log.Note("t", true, false, "idle");
        log.Note("t", true, true, "idle");
        clock.Advance(TimeSpan.FromSeconds(59));
        log.Note("t", null, null, "unreadable");
        Assert.Single(lines);
        clock.Advance(TimeSpan.FromSeconds(1));
        log.Note("t", true, false, "idle");
        Assert.Contains("reason=busy idle=false composerEmpty=true footer=turn", lines[0]);
        Assert.Contains("reason=composerNotEmpty idle=true composerEmpty=false footer=idle", lines[1]);
        log.Note("other", null, null, "unreadable");
        Assert.Contains("reason=screenUnreadable idle=unknown composerEmpty=unknown footer=unreadable", lines[2]);
    }

    [Theory, InlineData("targetEnded"), InlineData("noBinding")]
    public void Known_target_failures_keep_their_closed_deferral_cause(string cause)
    {
        var lines = new List<string>();
        new SubmitDeferralLog(clock, lines.Add).Note("t", null, null, cause);
        Assert.Equal($"submit deferred: target t reason={cause} idle=unknown composerEmpty=unknown footer={cause}", Assert.Single(lines));
    }

    [Theory]
    [InlineData("interrupt")]
    [InlineData("enqueue")]
    [InlineData("clear-input")]
    [InlineData("no-background")]
    [InlineData("working")]
    [InlineData("draft")]
    [InlineData("shell")]
    [InlineData("vim")]
    [InlineData("narrow")]
    [InlineData("dialog")]
    public void Idle_background_evidence_never_overrides_an_active_turn_or_unsafe_composer(string change)
    {
        var session = new Session { Id = "t", Agent = AgentKind.Copilot, Status = change == "working" ? SessionStatus.Working : SessionStatus.Idle,
            StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch,
            Activity = new() { Background = Background.Of(0, change == "no-background" ? 0 : 1) } };
        var footer = "Interactive \u00B7 ctrl+c stop agents";
        if (change == "interrupt") footer += " ctrl+c interrupt";
        if (change == "enqueue") footer += " ctrl+q enqueue";
        if (change == "clear-input") footer = "Interactive \u00B7 ctrl+c clear input \u00B7 ctrl+q enqueue";
        if (change == "shell") footer += " \u00B7 Shell";
        if (change == "vim") footer += " \u00B7 -- NORMAL --";
        string[] rows = [new('\u2500', change == "narrow" ? 79 : 96), change == "draft" ? "\u276F private draft" : "\u276F ",
            new('\u2500', change == "narrow" ? 79 : 96), footer, change == "dialog" ? "Enter to confirm" : ""];
        var read = LaneScreens.Map(session, rows);
        Assert.False(read.Idle == true && read.Empty == true);
    }

    // #6307 requirement 3: an unanchored box holding a person's words, a token and a path with a user name.
    static readonly string[] Unchecked = [.. Box[..3], "\u2503 deploy ghp_Secret123 from C:\\Users\\alice\\notes  Shell", .. Box[4..], " \u25B8 src/notes.md  Plan"];

    [Fact]
    public async Task A_failed_composer_check_keeps_one_redacted_sample_a_minute_without_the_reply_or_secrets()
    {
        var folder = Directory.CreateTempSubdirectory("composer-samples-");
        try
        {
            // Fixed, not random: the sample holds the id, and a random one can contain "123", which the check below forbids.
            var id = "0f9e8d7c-6b5a-4f3e-8d2c-0b9a8e7f6d5c";
            var transcript = Directory.CreateDirectory(Path.Combine(folder.FullName, "home", "session-state", id)).FullName;
            File.WriteAllText(Path.Combine(transcript, "events.jsonl"), """{"type":"session.start","data":{"copilotVersion":"1.0.122"}}""" + "\n");
            var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1) with { Id = id, ProcessId = 100 }] };
            source.Binding = _ => new(100, clock.GetUtcNow());
            var rows = Unchecked;
            var samples = new ComposerSamples(Path.Combine(folder.FullName, "samples"), clock, Path.Combine(folder.FullName, "home"));
            var screens = LaneScreens.Create(source, new Screen(() => Task.FromResult(new ConsoleScreen(rows, null))), clock, samples: samples);
            string[] Kept() => Directory.Exists(Path.Combine(folder.FullName, "samples")) ? Directory.GetFiles(Path.Combine(folder.FullName, "samples")) : [];

            await screens.RefreshAsync(id);
            clock.Advance(TimeSpan.FromSeconds(59));
            await screens.RefreshAsync(id);
            var text = File.ReadAllText(Assert.Single(Kept()));
            foreach (var secret in new[] { "deploy", "Secret", "123", "alice", "notes", "Done", "Plan" }) { Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase); }
            Assert.Contains("cli=1.0.122", text);
            Assert.Contains("anchor=unknown anchor=rowsBelow", text);
            Assert.Contains($"rowsRead=7 longestRow={Unchecked.Max(r => r.Length)} rowsKept=7", text);
            Assert.Contains("\u2503 xxxxxx xxx_xxxxxx999 xxxx x:\\xxxxx\\xxxxx\\xxxxx  xxxxx\n", text);
            Assert.Contains(" \u2190 open sidebar \u00B7 Interactive \u00B7 xxxxx xxx \u00B7 / commands \u00B7 ? help \u00B7 xxx xxxx xxx", text);

            rows = Box;
            clock.Advance(TimeSpan.FromSeconds(1));
            await screens.RefreshAsync(id);
            Assert.Single(Kept());
            rows = Unchecked;
            await screens.RefreshAsync(id);
            Assert.Equal(2, Kept().Length);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Composer_samples_are_bounded_in_rows_row_length_and_files_dropping_the_oldest()
    {
        var folder = Directory.CreateTempSubdirectory("composer-samples-");
        try
        {
            var samples = new ComposerSamples(folder.FullName, clock);
            var tall = Enumerable.Range(0, 500).Select(i => i == 499 ? "last " + new string('\u2500', 1000) : $"row {i}").ToArray();
            var ids = Enumerable.Range(0, ComposerSamples.MaxFiles + 5).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
            foreach (var id in ids) { samples.Note(id, tall, "unknown"); clock.Advance(TimeSpan.FromMilliseconds(10)); }
            var kept = Directory.GetFiles(folder.FullName).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(ComposerSamples.MaxFiles, kept.Length);
            Assert.EndsWith($"-{ids[5]}.txt", kept[0]);
            var lines = File.ReadAllLines(kept[^1]);
            Assert.Contains("rowsRead=500 longestRow=1005 rowsKept=80", lines);
            var body = lines.SkipWhile(l => l != "---").Skip(1).ToArray();
            Assert.Equal(ComposerSamples.MaxRows, body.Length);
            Assert.Equal("xxx 999", body[0]);
            Assert.Equal(ComposerSamples.MaxRowChars, body[^1].Length);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Composer_samples_keep_no_session_name_or_odd_cli_version_and_stop_when_the_oldest_cannot_be_deleted()
    {
        var folder = Directory.CreateTempSubdirectory("composer-samples-");
        try
        {
            var id = Guid.NewGuid().ToString("D");
            var transcript = Directory.CreateDirectory(Path.Combine(folder.FullName, "home", "session-state", id)).FullName;
            File.WriteAllText(Path.Combine(transcript, "events.jsonl"), """{"type":"session.start","data":{"copilotVersion":"privateToken123"}}""" + "\n");
            var dir = Path.Combine(folder.FullName, "samples");
            var samples = new ComposerSamples(dir, clock, Path.Combine(folder.FullName, "home"));
            samples.Note("alice-private-session", Unchecked, "unknown");
            samples.Note(id, Unchecked, "unknown");
            var all = string.Join("\n", Directory.GetFiles(dir).Select(f => f + "\n" + File.ReadAllText(f)));
            Assert.DoesNotContain("alice", all, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("privateToken", all, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cli=unknown", all);

            // A rule over a prompt, someone's words under a rule, or a prompt-like row under a whole box: no row there keeps a label.
            foreach (var screen in new[] { new[] { "\u2500\u2500\u2500\u2500", "\u276F private  Shell" }, new[] { "question text", "\u2500\u2500\u2500\u2500", "Plan" },
                new[] { "\u257B\u2584\u2584", "\u2503", "\u2579\u2580\u2580", "\u276F private  Plan" } })
            {
                var other = Guid.NewGuid().ToString("D");
                samples.Note(other, screen, "unknown");
                var kept = File.ReadAllText(Directory.GetFiles(dir, $"*-{other}.txt").Single());
                Assert.DoesNotContain("Shell", kept);
                Assert.DoesNotContain("Plan", kept);
            }

            for (var i = 0; i < ComposerSamples.MaxFiles; i++) { clock.Advance(TimeSpan.FromMilliseconds(10)); samples.Note(Guid.NewGuid().ToString("D"), Unchecked, "unknown"); }
            // A file another process holds open: on Windows it cannot be deleted, and the cap must still hold.
            using (new FileStream(Directory.GetFiles(dir).Order(StringComparer.Ordinal).First(), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                for (var i = 0; i < 5; i++) { clock.Advance(TimeSpan.FromMilliseconds(10)); samples.Note(Guid.NewGuid().ToString("D"), Unchecked, "unknown"); }
                Assert.True(Directory.GetFiles(dir).Length <= ComposerSamples.MaxFiles);
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}
