using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Core.Watch;
using AgentBridge.Protocol;
using Xunit;

// Session watch slice 3 (#6584, docs/design/session-watch.md): R2 and R3 judged against the durable owner record of the exact process
// discovery bound, and an end explained only by a host stop of that very process or the agent's own clean exit. Person only.
public class WatchOwnersTests
{
    static readonly DateTimeOffset T = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset Launched = T.AddHours(-3);
    const string Boss = "agent:0123456789abcdef0123456789abcdef/b0145972-86b8-4244-b6f5-f08e9993733a";

    sealed class Ends : ISessionEnds
    {
        public readonly HashSet<string> Clean = [];
        public bool? Ended(AgentKind agent, string id) => Clean.Contains(id) ? true : null;
    }

    sealed class Rig
    {
        public DateTimeOffset Now = T;
        public readonly Dictionary<string, SessionProcess> Processes = [];
        // The owner record: written for one session at one process start (OwnerRecordStore.Read matches the start exactly).
        public readonly Dictionary<string, DateTimeOffset> Records = [];
        public readonly List<(string Session, DateTimeOffset Launched, DateTimeOffset At)> Noted = [];
        public readonly Ends Ends = new();
        public List<Session> Live = [];
        public bool Held;
        public readonly List<string> Sent = [];
        WatchOwners? owners;
        public WatchOwners Owners => owners ??= new(id => Processes.GetValueOrDefault(id),
            (id, at) => Records.TryGetValue(id, out var r) && r == at ? Boss : null, Ends, (id, l, at) => Noted.Add((id, l, at)), () => Now);

        public void Launch(string id, int pid = 40, bool record = true)
        {
            Processes[id] = new(pid, Launched);
            if (record) { Records[id] = Launched; }
        }

        public void Vanish(string id) { Live.RemoveAll(s => s.Id == id); Processes.Remove(id); }

        // One loop pass, as the host runs it: R1 to R3, no R4 before slice 2.
        public void Pass(SessionWatchLoop loop) => loop.Pass();

        public SessionWatchLoop Loop() => SessionWatchLoop.Create(() => Live, () => Held,
            new WatchSettings { Rules = new HashSet<WatchRule> { WatchRule.Prompt, WatchRule.Idle, WatchRule.Missing } },
            (title, body, _) => Sent.Add($"{title}|{body}"), () => Now, _ => { }, Owners);
    }

    static Session S(string id, SessionStatus status, DateTimeOffset since, string? response = null) => new()
    {
        Id = id, Agent = AgentKind.Copilot, Status = status, StatusSince = since, UpdatedAt = since,
        Activity = new Activity { TurnCount = 1, Response = response },
    };

    [Fact]
    public void The_owner_is_the_record_for_the_exact_bound_process_and_a_reused_pid_with_another_start_is_never_owned()
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1");
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Working, T)];
        rig.Owners.Observe(rig.Live, held: false);
        Assert.Equal(Boss, rig.Owners.OwnerOf("aaaaaaaa-1"));

        rig.Processes["aaaaaaaa-1"] = new(40, Launched.AddSeconds(1));
        rig.Owners.Observe(rig.Live, held: false);
        Assert.Null(rig.Owners.OwnerOf("aaaaaaaa-1"));

        // No trusted start: no owner, never the last one bound.
        rig.Processes["aaaaaaaa-1"] = new(40, Launched);
        rig.Owners.Observe(rig.Live, held: false);
        Assert.Equal(Boss, rig.Owners.OwnerOf("aaaaaaaa-1"));
        rig.Processes["aaaaaaaa-1"] = new(40, null);
        rig.Owners.Observe(rig.Live, held: false);
        Assert.Null(rig.Owners.OwnerOf("aaaaaaaa-1"));
    }

    // R2 and R3 know their owner, but the only sink is the person's push: nothing is addressed to the agent and no text names it.
    [Fact]
    public void R2_and_R3_go_only_to_the_person_and_never_name_the_owning_agent()
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1");
        rig.Launch("bbbbbbbb-1", pid: 41);
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Working, T.AddHours(-1)), S("bbbbbbbb-1", SessionStatus.Working, T)];
        var notices = new List<WatchNotice>();
        var texts = new List<string>();
        var loop = SessionWatchLoop.Create(() => rig.Live, () => false,
            new WatchSettings { Rules = new HashSet<WatchRule> { WatchRule.Idle, WatchRule.Missing } },
            (title, body, n) => { texts.Add(title + body); notices.AddRange(n ?? []); }, () => rig.Now, _ => { }, rig.Owners);
        loop.Pass();
        rig.Vanish("bbbbbbbb-1");
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Idle, T)];
        loop.Pass();
        rig.Now = T.AddMinutes(21);
        loop.Pass();

        Assert.Equal([WatchRule.Idle, WatchRule.Missing], notices.Select(n => n.Rule).Distinct().Order());
        Assert.All(notices, n => Assert.Equal(Boss, n.Owner));
        Assert.All(texts, t => Assert.DoesNotContain("b0145972", t));
        Assert.All(texts, t => Assert.DoesNotContain("agent:", t));
    }

    [Fact]
    public void A_session_with_no_owner_record_raises_neither_R2_nor_R3()
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1", record: false);
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Idle, T.AddHours(-1))];
        var loop = rig.Loop();
        rig.Pass(loop);
        rig.Vanish("aaaaaaaa-1");
        rig.Now = T.AddMinutes(1);
        rig.Pass(loop);
        Assert.Empty(rig.Sent);
    }

    [Fact]
    public void An_owned_session_that_vanishes_with_no_end_on_record_is_R3_to_the_person()
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1");
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Working, T)];
        var loop = rig.Loop();
        rig.Pass(loop);
        rig.Vanish("aaaaaaaa-1");
        rig.Now = T.AddMinutes(1);
        rig.Pass(loop);
        Assert.Equal(["1 session needs you|1 missing: aaaaaaaa"], rig.Sent);
        Assert.Empty(rig.Noted);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("clean-exit")]
    public void An_owned_session_ended_by_a_stop_or_a_clean_exit_is_not_R3_and_its_record_is_closed(string how)
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1");
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Working, T)];
        var loop = rig.Loop();
        rig.Pass(loop);
        if (how == "stop") { rig.Owners.Stopped("aaaaaaaa-1", 40, Launched); }
        else { rig.Ends.Clean.Add("aaaaaaaa-1"); }
        rig.Vanish("aaaaaaaa-1");
        rig.Now = T.AddMinutes(1);
        rig.Pass(loop);
        Assert.Empty(rig.Sent);
        // A stop closes its record when it happens; a clean exit when the watch reads it.
        Assert.Equal([("aaaaaaaa-1", Launched, how == "stop" ? T : T.AddMinutes(1))], rig.Noted);
    }

    [Fact]
    public void A_stop_between_samples_closes_its_exact_record_with_no_watch_pass()
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1");
        rig.Owners.Stopped("aaaaaaaa-1", 40, Launched);
        Assert.Equal([("aaaaaaaa-1", Launched, T)], rig.Noted);
    }

    [Theory]
    [InlineData(40, true)]
    [InlineData(41, false)]
    public void A_clean_exit_pruned_before_the_watch_reads_it_is_still_not_R3_for_that_process(int pid, bool explained)
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1");
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Working, T)];
        var loop = rig.Loop();
        rig.Pass(loop);
        rig.Owners.EndedPruned(AgentKind.Copilot, "aaaaaaaa-1", pid);
        rig.Owners.Observe(rig.Live, held: false);
        rig.Vanish("aaaaaaaa-1");
        rig.Now = T.AddMinutes(1);
        rig.Pass(loop);
        Assert.Equal(explained ? [] : ["1 session needs you|1 missing: aaaaaaaa"], rig.Sent);
        Assert.Equal(explained ? [("aaaaaaaa-1", Launched, T.AddMinutes(1))] : [], rig.Noted);
    }

    [Theory]
    [InlineData(41, 0)]
    [InlineData(40, 1)]
    public void A_stop_of_another_incarnation_never_explains_the_vanish(int pid, int laterSeconds)
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1");
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Working, T)];
        var loop = rig.Loop();
        rig.Pass(loop);
        rig.Owners.Stopped("aaaaaaaa-1", pid, Launched.AddSeconds(laterSeconds));
        rig.Vanish("aaaaaaaa-1");
        rig.Now = T.AddMinutes(1);
        rig.Pass(loop);
        Assert.Equal(["1 session needs you|1 missing: aaaaaaaa"], rig.Sent);
        // The stop closes only the incarnation it named, never the bound one by its start alone; the watch explains nothing.
        Assert.Equal(pid == 40 ? [("aaaaaaaa-1", Launched.AddSeconds(laterSeconds), T)] : [], rig.Noted);
    }

    [Fact]
    public void A_vanish_while_discovery_is_held_raises_nothing_and_forgets_nothing()
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1");
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Working, T)];
        var loop = rig.Loop();
        rig.Pass(loop);
        rig.Vanish("aaaaaaaa-1");
        rig.Held = true;
        rig.Now = T.AddHours(30);
        rig.Pass(loop);
        Assert.Empty(rig.Sent);
        Assert.Equal(Boss, rig.Owners.OwnerOf("aaaaaaaa-1"));
    }

    [Fact]
    public void R2_fires_for_an_owned_session_idle_with_work_and_never_for_one_that_delivered()
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1");
        rig.Launch("bbbbbbbb-2", pid: 41);
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Working, T.AddHours(-1)), S("bbbbbbbb-2", SessionStatus.Working, T.AddHours(-1))];
        var loop = rig.Loop();
        rig.Pass(loop);
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Idle, T), S("bbbbbbbb-2", SessionStatus.Idle, T, response: "Done, PR is open.")];
        rig.Pass(loop);
        rig.Now = T.AddMinutes(21);
        rig.Pass(loop);
        Assert.Equal(["1 session finished/idle|1 idle with work: aaaaaaaa"], rig.Sent);
    }

    [Fact]
    public void A_vanished_session_is_forgotten_after_a_day_and_its_stop_with_it()
    {
        var rig = new Rig();
        rig.Launch("aaaaaaaa-1");
        rig.Live = [S("aaaaaaaa-1", SessionStatus.Working, T)];
        rig.Owners.Observe(rig.Live, held: false);
        rig.Owners.Stopped("aaaaaaaa-1", 40, Launched);
        rig.Vanish("aaaaaaaa-1");
        rig.Owners.Observe(rig.Live, held: false);
        rig.Now = T.AddHours(26);
        rig.Owners.Observe(rig.Live, held: false);
        Assert.Null(rig.Owners.OwnerOf("aaaaaaaa-1"));
        Assert.False(rig.Owners.Ended("aaaaaaaa-1"));
    }
}
