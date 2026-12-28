using AgentBridge.Host.Core.Watch;
using AgentBridge.Protocol;
using Xunit;

// Session watch S4a (docs/design/session-watch.md, "When the watch itself fails"): one pass sends ONE digest; a loop that throws is
// survived once per hour, and the second failure in an hour raises ONE "stopped" notice and ends. The last-pass time is the heartbeat.
public class SessionWatchLoopTests
{
    static readonly DateTimeOffset T = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    static Session Stuck(string id, string? title = null) => new()
    {
        Id = id, Agent = AgentKind.Claude, Status = SessionStatus.Waiting, StatusSince = T.AddMinutes(-6), UpdatedAt = T,
        Activity = new Activity { TurnCount = 1 }, Title = title,
    };

    sealed class Rig
    {
        public readonly List<(string Title, string Body)> Sent = [];
        public readonly List<WatchNotice> Notices = [];
        public readonly List<string> Logged = [];
        public DateTimeOffset Now = T;
        public Func<IReadOnlyList<Session>> Snapshot = () => [];
        public bool Held;
        SessionWatchLoop? loop;
        public SessionWatchLoop Loop => loop ??= new(() => Snapshot(), () => Held, new SessionWatch(new WatchSettings(), _ => null),
            (t, b, _) => Sent.Add((t, b)), () => Now, Logged.Add);
    }

    static Task Start(Rig rig, CancellationToken ct, Func<CancellationToken, Task> wait, Func<string, bool>? launched = null) =>
        SessionWatchLoop.Start(() => rig.Snapshot(), () => rig.Held,
            new WatchSettings { Rules = new HashSet<WatchRule> { WatchRule.Prompt, WatchRule.Finished } },
            (t, b, notices) => { rig.Sent.Add((t, b)); rig.Notices.AddRange(notices ?? []); },
            rig.Logged.Add, ct, () => rig.Now, wait, launched: launched);

    static Session Finished(string id) => Stuck(id, "private title") with
    {
        Status = SessionStatus.Idle, StatusSince = T, Activity = new Activity { TurnCount = 1, Response = "Delivered." },
    };

    [Fact]
    public async Task Start_offers_150_delivered_idle_sessions_in_one_person_digest_after_thirty_minutes()
    {
        var sessions = Enumerable.Range(0, 150).Select(i => Finished($"done-{i:000}")).ToArray();
        var rig = new Rig { Snapshot = () => sessions.Select(s => s with { Status = SessionStatus.Working }).ToArray() };
        using var cts = new CancellationTokenSource();
        var passes = 0;
        await Start(rig, cts.Token, _ =>
        {
            rig.Snapshot = () => sessions;
            rig.Now = T.AddMinutes(passes++ switch { 0 => 0, 1 => 29, 2 => 30, _ => 59 });
            if (passes == 5) cts.Cancel();
            return Task.CompletedTask;
        });

        var notice = Assert.Single(rig.Sent);
        Assert.Equal("150 sessions finished/idle", notice.Title);
        Assert.Equal("150 finished and idle: " +
            string.Join(", ", sessions.Take(10).Select(s => s.Id)) + " and 140 more", notice.Body);
        Assert.Equal(150, rig.Notices.Count);
        Assert.All(rig.Notices, n => { Assert.Equal(WatchRule.Finished, n.Rule); Assert.Null(n.Owner); });
        Assert.All(sessions, s => Assert.Equal(SessionStatus.Idle, s.Status));
        Assert.Empty(rig.Logged);
    }

    [Fact]
    public async Task Start_with_default_rules_and_no_owner_rules_never_offers_an_agent_launched_fleet_session_as_finished()
    {
        Session[] sessions = [Finished("fleet-1"), Finished("person-1")];
        var rig = new Rig { Snapshot = () => sessions.Select(s => s with { Status = SessionStatus.Working }).ToArray() };
        using var cts = new CancellationTokenSource();
        var passes = 0;
        await Start(rig, cts.Token, _ =>
        {
            rig.Snapshot = () => sessions;
            rig.Now = T.AddMinutes(passes++ == 0 ? 0 : 30);
            if (passes == 3) cts.Cancel();
            return Task.CompletedTask;
        }, launched: id => id == "fleet-1");

        var notice = Assert.Single(rig.Notices);
        Assert.Equal("person-1", notice.Session);
    }

    [Fact]
    public async Task Start_never_offers_a_session_first_seen_idle_after_a_restart_even_with_an_old_answer()
    {
        var rig = new Rig { Now = T.AddHours(2), Snapshot = () => [Finished("restarted")] };
        using var cts = new CancellationTokenSource();
        await Start(rig, cts.Token, _ => { cts.Cancel(); return Task.CompletedTask; });
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Logged);
    }

    [Fact]
    public async Task Start_clears_delivery_when_work_resumes_and_never_offers_a_later_empty_idle_turn()
    {
        var session = Finished("done");
        var rig = new Rig { Snapshot = () => [session with { Status = SessionStatus.Working }] };
        using var cts = new CancellationTokenSource();
        var passes = 0;
        await Start(rig, cts.Token, _ =>
        {
            rig.Now = T.AddMinutes(++passes * 10);
            rig.Snapshot = () => [passes switch
            {
                1 => session,
                2 => session with { Status = SessionStatus.Working, StatusSince = rig.Now },
                _ => session with { StatusSince = T.AddMinutes(30), Activity = new Activity { TurnCount = 2 } },
            }];
            if (passes == 7) cts.Cancel();
            return Task.CompletedTask;
        });
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Logged);
    }

    [Fact]
    public async Task Start_holds_a_finished_offer_until_discovery_is_available_again()
    {
        var session = Finished("done");
        var rig = new Rig { Snapshot = () => [session with { Status = SessionStatus.Working }] };
        using var cts = new CancellationTokenSource();
        var passes = 0;
        await Start(rig, cts.Token, _ =>
        {
            rig.Snapshot = () => [session];
            rig.Now = T.AddMinutes(++passes == 1 ? 0 : 31);
            rig.Held = passes == 2;
            if (passes == 3) { Assert.Empty(rig.Sent); rig.Held = false; }
            if (passes == 4) cts.Cancel();
            return Task.CompletedTask;
        });
        Assert.StartsWith("1 finished and idle: ", Assert.Single(rig.Sent).Body);
        Assert.Empty(rig.Logged);
    }

    [Fact]
    public async Task Start_sends_one_digest_for_a_session_waiting_five_minutes_and_none_again_within_thirty()
    {
        var rig = new Rig { Snapshot = () => [Stuck("aaaaaaaa-1111", "secret title") with { StatusSince = T }] };
        using var cts = new CancellationTokenSource();
        var passes = 0;
        await Start(rig, cts.Token, _ =>
        {
            rig.Now = T.AddMinutes(++passes == 1 ? 5 : 34);
            if (passes == 3) cts.Cancel();
            return Task.CompletedTask;
        });
        var notice = Assert.Single(rig.Sent);
        Assert.Equal("1 session needs you", notice.Title);
        Assert.Contains("waiting at a prompt", notice.Body);
        Assert.Contains("aaaaaaaa", notice.Body);
        Assert.DoesNotContain("1111", notice.Body);
        Assert.DoesNotContain("secret", notice.Body);
        Assert.Empty(rig.Logged);
    }

    [Fact]
    public async Task Start_sends_nothing_while_discovery_is_held()
    {
        var rig = new Rig { Snapshot = () => [Stuck("aaaaaaaa-1")], Held = true };
        using var cts = new CancellationTokenSource();
        await Start(rig, cts.Token, _ => { cts.Cancel(); return Task.CompletedTask; });
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Logged);
    }

    [Fact]
    public async Task Start_ends_when_the_token_is_cancelled()
    {
        var reads = 0;
        var rig = new Rig { Snapshot = () => { reads++; return []; } };
        using var cts = new CancellationTokenSource();
        await Start(rig, cts.Token, ct =>
        {
            Assert.Equal(cts.Token, ct);
            cts.Cancel();
            return Task.FromCanceled(ct);
        });
        Assert.Equal(1, reads);
        Assert.Empty(rig.Logged);
        await Start(rig, cts.Token, _ => throw new InvalidOperationException("already cancelled"));
        Assert.Equal(1, reads);
    }

    [Fact]
    public void StartIfEnabled_starts_nothing_when_the_setting_is_off_even_with_push() =>
        Assert.Null(SessionWatchLoop.StartIfEnabled(false, true, () => throw new InvalidOperationException("started"),
            () => false, new WatchSettings(), (_, _, _) => throw new InvalidOperationException("sent"), _ => { }, CancellationToken.None));

    [Fact]
    public void StartIfEnabled_starts_nothing_when_push_is_unavailable_even_with_the_setting_on() =>
        Assert.Null(SessionWatchLoop.StartIfEnabled(true, false, () => throw new InvalidOperationException("started"),
            () => false, new WatchSettings(), (_, _, _) => throw new InvalidOperationException("sent"), _ => { }, CancellationToken.None));

    [Fact]
    public async Task StartIfEnabled_runs_a_pass_only_when_both_are_true()
    {
        var sent = new List<string>();
        using var cts = new CancellationTokenSource();
        var task = SessionWatchLoop.StartIfEnabled(true, true, () => [Stuck("aaaaaaaa-1")], () => false,
            new WatchSettings { Rules = new HashSet<WatchRule> { WatchRule.Prompt } },
            (_, body, _) => sent.Add(body), _ => { }, cts.Token, () => T,
            _ => { cts.Cancel(); return Task.CompletedTask; });
        Assert.NotNull(task);
        await task;
        Assert.Contains("waiting at a prompt", Assert.Single(sent));
    }

    [Fact]
    public void A_pass_over_three_stuck_sessions_sends_one_digest()
    {
        var rig = new Rig { Snapshot = () => [Stuck("aaaaaaaa-1"), Stuck("bbbbbbbb-2"), Stuck("cccccccc-3")] };
        rig.Loop.Pass();
        var (title, body) = Assert.Single(rig.Sent);
        Assert.Equal("3 sessions need you", title);
        Assert.StartsWith("3 waiting at a prompt: ", body);
    }

    [Fact]
    public void A_quiet_pass_sends_nothing_and_still_records_the_heartbeat()
    {
        var rig = new Rig();
        var loop = rig.Loop;
        Assert.Null(loop.LastPass);
        loop.Pass();
        Assert.Empty(rig.Sent);
        Assert.Equal(T, loop.LastPass);
    }

    [Fact]
    public void A_held_discovery_judges_nothing_but_the_pass_still_counts_as_alive()
    {
        var rig = new Rig { Snapshot = () => [Stuck("aaaaaaaa-1")], Held = true };
        var loop = rig.Loop;
        loop.Pass();
        Assert.Empty(rig.Sent);
        Assert.Equal(T, loop.LastPass);
    }

    [Fact]
    public void The_digest_names_a_session_by_a_short_id_never_by_its_title()
    {
        var rig = new Rig { Snapshot = () => [Stuck("aaaaaaaa-1111", title: "my secret prompt text")] };
        rig.Loop.Pass();
        var body = Assert.Single(rig.Sent).Body;
        Assert.DoesNotContain("secret", body);
        Assert.EndsWith("aaaaaaaa", body);
    }

    static async Task Run(SessionWatchLoop loop, int passes)
    {
        using var cts = new CancellationTokenSource();
        var left = passes;
        await loop.RunAsync(_ => { if (--left <= 0) { cts.Cancel(); } return Task.CompletedTask; }, cts.Token);
    }

    [Fact]
    public async Task One_failure_is_survived_and_the_next_pass_runs()
    {
        var rig = new Rig();
        var calls = 0;
        rig.Snapshot = () => ++calls == 1 ? throw new InvalidOperationException("boom") : [Stuck("aaaaaaaa-1")];
        await Run(rig.Loop, 3);
        Assert.Equal("1 session needs you", Assert.Single(rig.Sent).Title);
        Assert.Contains(rig.Logged, l => l.Contains("InvalidOperationException"));
    }

    [Fact]
    public async Task A_second_failure_within_an_hour_sends_one_stopped_notice_and_ends_the_loop()
    {
        var rig = new Rig { Snapshot = () => throw new InvalidOperationException("boom") };
        await Run(rig.Loop, 10);
        var (title, _) = Assert.Single(rig.Sent);
        Assert.Equal("Session watch stopped", title);
    }

    [Fact]
    public async Task Two_failures_more_than_an_hour_apart_are_both_survived()
    {
        var rig = new Rig();
        var calls = 0;
        rig.Snapshot = () => { rig.Now = T.AddHours(calls * 2); return ++calls <= 2 ? throw new InvalidOperationException("boom") : []; };
        await Run(rig.Loop, 4);
        Assert.Empty(rig.Sent);
        Assert.Equal(4, calls);
        Assert.NotNull(rig.Loop.LastPass);
    }

    [Fact]
    public async Task Two_failures_exactly_one_hour_apart_count_as_inside_the_hour()
    {
        var rig = new Rig();
        var calls = 0;
        rig.Snapshot = () => { rig.Now = T.AddHours(calls++); throw new InvalidOperationException("boom"); };
        await Run(rig.Loop, 10);
        Assert.Equal("Session watch stopped", Assert.Single(rig.Sent).Title);
    }

    [Fact]
    public async Task A_failing_pass_does_not_move_the_heartbeat()
    {
        var rig = new Rig();
        var loop = rig.Loop;
        loop.Pass();
        rig.Snapshot = () => throw new InvalidOperationException("boom");
        rig.Now = T.AddMinutes(5);
        await Run(loop, 1);
        Assert.Equal(T, loop.LastPass);
    }

    [Fact]
    public async Task A_stopped_notice_that_cannot_be_sent_is_logged_and_the_loop_still_ends()
    {
        var logged = new List<string>();
        var loop = new SessionWatchLoop(() => throw new InvalidOperationException("boom"), () => false,
            new SessionWatch(new WatchSettings(), _ => null), (_, _, _) => throw new IOException("push"), () => T, logged.Add);
        await Run(loop, 10);
        Assert.Contains(logged, l => l.Contains("stopped notice") && l.Contains("IOException"));
    }

    [Fact]
    public async Task A_cancelled_pass_ends_the_loop_without_counting_as_a_failure()
    {
        var rig = new Rig { Snapshot = () => throw new OperationCanceledException() };
        await Run(rig.Loop, 10);
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Logged);
    }

    [Fact]
    public async Task A_wait_that_throws_ends_the_loop_with_a_log_line_and_no_exception()
    {
        var rig = new Rig();
        await rig.Loop.RunAsync(_ => throw new IOException("timer"), CancellationToken.None);
        Assert.Contains(rig.Logged, l => l.Contains("IOException"));
        Assert.Empty(rig.Sent);
    }

    // #6579 (S5c): R5 host health runs in the same pass and joins the ONE digest; there is never a second push.
    static WatchNotice Cpu => new(WatchRule.Host, "", null, TimeSpan.FromMinutes(5), false) { Text = "Host CPU has been at or above 85% for 5 minutes." };

    Task StartWithHost(Rig rig, CancellationToken ct, Func<CancellationToken, Task> wait, Func<DateTimeOffset, IReadOnlyList<WatchNotice>> host) =>
        SessionWatchLoop.Start(() => rig.Snapshot(), () => rig.Held, new WatchSettings { Rules = new HashSet<WatchRule> { WatchRule.Prompt } },
            (t, b, _) => rig.Sent.Add((t, b)), rig.Logged.Add, ct, () => rig.Now, wait, host: host);

    [Fact]
    public async Task A_stuck_session_and_high_cpu_in_one_pass_send_one_digest_with_both()
    {
        var rig = new Rig { Snapshot = () => [Stuck("aaaaaaaa-1")] };
        using var cts = new CancellationTokenSource();
        await StartWithHost(rig, cts.Token, _ => { cts.Cancel(); return Task.CompletedTask; }, _ => [Cpu]);
        var digest = Assert.Single(rig.Sent);
        Assert.Equal("1 session needs you", digest.Title);
        Assert.Contains("1 waiting at a prompt: aaaaaaaa", digest.Body);
        Assert.Contains("Host CPU has been at or above 85% for 5 minutes.", digest.Body);
    }

    [Fact]
    public async Task High_cpu_alone_sends_one_host_digest_and_a_healthy_host_sends_nothing()
    {
        var rig = new Rig();
        var host = new List<WatchNotice> { Cpu };
        using var cts = new CancellationTokenSource();
        var passes = 0;
        await StartWithHost(rig, cts.Token, _ => { host.Clear(); if (++passes == 2) cts.Cancel(); return Task.CompletedTask; }, _ => host.ToList());
        var digest = Assert.Single(rig.Sent);
        Assert.Equal("This host needs you", digest.Title);
        Assert.Equal("Host CPU has been at or above 85% for 5 minutes.", digest.Body);
    }

    [Fact]
    public async Task A_failing_host_evaluator_is_survived_once_per_hour_like_any_pass()
    {
        var rig = new Rig();
        var calls = 0;
        using var cts = new CancellationTokenSource();
        await StartWithHost(rig, cts.Token, _ => { rig.Now = rig.Now.AddMinutes(1); return Task.CompletedTask; },
            _ => ++calls switch { 1 => throw new InvalidOperationException("sampler"), 2 => [Cpu], _ => throw new InvalidOperationException("again") });
        Assert.Equal(3, calls);
        Assert.Equal(["This host needs you", "Session watch stopped"], rig.Sent.Select(s => s.Title));
        Assert.Equal(2, rig.Logged.Count(l => l.Contains("a pass failed (InvalidOperationException)")));
    }}
