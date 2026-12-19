using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Launch;
using Xunit;

// #8439: after an update, a keeper an earlier release started is replaced by one of this release at its next idle moment, with nobody
// doing anything and the session keeping its conversation. Before this a keeper ran the release that started it for ever.
public sealed partial class HeadlessLauncherTests
{
    DateTimeOffset at = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    readonly List<string> refreshLog = [];
    readonly List<(string Session, string What)> said = [];
    readonly List<Guid> resumed = [];
    readonly List<string> unresumedSaid = [];
    readonly HashSet<int> gone = [];
    readonly List<KeeperProcess> killed = [];
    int nextPid = 6000;
    KeeperProcess? lastSpawn;
    // How the next resumed keeper fails: it never registers, or registers and ends without loading the session. Null: it loads it.
    string? fails;

    // The host after the update: it started none of the keepers it serves and reads an earlier release for each.
    HeadlessLauncher Updated(string read = Earlier)
    {
        var host = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return lastSpawn = new(nextPid++, at); }, () => at, refreshLog.Add,
            alive: k => !gone.Contains(k.Pid), terminate: k => { killed.Add(k); gone.Add(k.Pid); return true; })
        { KeeperCheck = TimeSpan.FromMilliseconds(10), Release = Ours, ReleaseOf = _ => read });
        host.ResumeFailed = (session, _) => unresumedSaid.Add(session);
        return host;
    }

    KeeperRefresh Refresh(HeadlessLauncher host, Func<bool>? enabled = null, Func<bool>? stopping = null) =>
        new(host, (key, ct) => Resume(host, key, ct), () => at, refreshLog.Add)
        { Enabled = enabled ?? (() => true), Stopping = stopping ?? (() => false), Said = (session, what) => said.Add((session, what)) };

    // LaunchService.ResumeRefreshedAsync's part and the new keeper's: spawned to load the session, it registers at the resume's nonce
    // and names the same session again, unless `fails` says how it does not.
    async Task<string?> Resume(HeadlessLauncher host, Guid key, CancellationToken ct)
    {
        resumed.Add(key);
        if (host.Suspended().FirstOrDefault(s => s.Key == key) is not { } suspended) { return "its launch is not suspended, or its settings were not kept"; }
        var resuming = host.ResumeAsync(Start(key), suspended.Session, ct);
        var keeper = lastSpawn!;
        Assert.Equal(suspended.Session, Value(spawned[^1].Arguments, "--resume"));
        if (fails == "unregistered") { gone.Add(keeper.Pid); return await resuming; }
        Assert.Null(await host.Registration()!.RegisterAsync(key, Guid.Parse(Value(spawned[^1].Arguments, "--nonce")), keeper));
        if (fails == "unloaded") { gone.Add(keeper.Pid); return await resuming; }
        Assert.Null(host.CommitClaimed(key, () => host.Launch()!.CommitSession(key, keeper.Identity, suspended.Session)));
        host.Committed(key, suspended.Session);
        host.Registered(key, new KeeperChannelsTests.Chan());
        var failed = await resuming;
        // The same keeper naming its session again later (its link reconnected) is still acked: an earlier try's give-up does not stand.
        Assert.Null(host.CommitClaimed(key, () => host.Launch()!.CommitSession(key, keeper.Identity, suspended.Session)));
        return failed;
    }

    // A keeper an earlier host started, registered again with this one; `turn`: what it reports over that connection (null: no turn;
    // "-": nothing yet). `claimed`: the store holds a live dispatch claim for its session.
    async Task<(Guid Key, string Session, Guid? Op, KeeperChannelsTests.Chan Channel)> Older(HeadlessLauncher before, HeadlessLauncher host, string? turn = null, bool claimed = false, int held = 0)
    {
        var keeper = await Connected(before, claimed ? "t7" : null);
        var channel = await Again(host, keeper.Key, keeper.Nonce);
        if (turn != "-")
        {
            host.Channels.Report(channel, JsonSerializer.SerializeToElement(new { request = keeper.Key.ToString("D"), turn, since = turn is null ? null : at.ToString("O"), held, urgent = 0 }), at);
        }
        return (keeper.Key, keeper.Session, keeper.Op, channel);
    }

    Guid Mail(string session)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("mail");
        var op = Guid.NewGuid();
        Assert.NotNull(Store()!.Admit(Envelope.Create(new(1, op, "acct", new(session, AddressMode.SuccessorAllowed, null), Guid.NewGuid(), 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes, DateTimeOffset.UtcNow, null, "c", null, null), new(OriginKind.Agent, "local", "peer"))).Receipt);
        return op;
    }

    [Fact]
    public async Task An_idle_keeper_of_an_earlier_release_is_ended_and_its_session_resumed_under_a_keeper_of_this_one()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var host = Updated();
        var refresh = Refresh(host);
        var older = await Older(Open(), host);
        at += refresh.Settle;

        await refresh.PassAsync(default);

        // Suspended and asked to end; nothing is resumed beside a keeper that still runs (it holds its session's drain until it exits).
        Assert.True(Store()!.Launch(older.Key)!.Suspended);
        Assert.Equal(["keeper.end"], older.Channel.Sent);
        await refresh.PassAsync(default);
        Assert.Empty(resumed);

        gone.Add(Keeper.Pid);
        await refresh.PassAsync(default);

        // The same session, under a new keeper process this host started: the conversation is loaded, never started again.
        Assert.Equal(older.Key, Assert.Single(resumed));
        var row = Store()!.Launch(older.Key)!;
        Assert.Equal((true, lastSpawn!.Identity, older.Session), (row.Registered, row.Keeper, row.Session));
        Assert.Equal(older.Key, Store()!.LaunchOf(older.Session));
        Assert.Equal(Ours, host.KeeperOf(older.Key)!.Release);
        Assert.Empty(host.OlderKeepers());
        // An idle refresh interrupts nothing: it is logged, and no person is told.
        Assert.Empty(said);
        Assert.Contains(refreshLog, l => l.StartsWith($"[keeper-refresh] session {older.Session[..8]}: it was idle; its keeper ran {Earlier} and was ended, and the session was resumed under a keeper of release {Ours}", StringComparison.Ordinal));

        at += TimeSpan.FromHours(1);
        await refresh.PassAsync(default);
        Assert.Single(resumed);
        Assert.Empty(unresumedSaid);
    }

    // What holds a refresh back before the limit: each of these alone leaves the keeper registered and unasked.
    [Theory]
    [InlineData("unheard")]         // it has reported nothing over this connection: silence is not idle
    [InlineData("in-turn")]         // a turn open by its own report
    [InlineData("claimed")]         // idle by its report, but the store holds a live dispatch claim for its session
    [InlineData("queued")]          // mail still to hand to it
    [InlineData("unsettled")]       // it (re)connected less than the settle time ago
    [InlineData("same-release")]    // it runs this host's release
    [InlineData("stopping")]        // the host is stopping
    [InlineData("update-stopping")] // an update's stop is under way
    [InlineData("off")]             // the person's switch
    [InlineData("unresumable")]     // its launch settings were not kept, so it could not be resumed
    public async Task A_keeper_is_not_refreshed_while_it_is_not_idle_or_the_host_must_not(string why)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var host = Updated(why == "same-release" ? Ours : Earlier);
        var refresh = Refresh(host, () => why != "off", () => why == "stopping");
        var older = await Older(Open(), host, why switch { "unheard" => "-", "in-turn" => "t1", _ => null }, claimed: why == "claimed");
        if (why == "queued") { Mail(older.Session); }
        if (why == "update-stopping") { Assert.NotNull(await host.SuspendForUpdateAsync()); }
        if (why == "unresumable") { File.Delete(Path.Combine(root, "launches", older.Key.ToString("N") + ".json")); }
        at += why == "unsettled" ? refresh.Settle - TimeSpan.FromSeconds(1) : refresh.Limit - TimeSpan.FromSeconds(1);

        await refresh.PassAsync(default);
        await refresh.PassAsync(default);

        Assert.True(Store()!.Launch(older.Key)!.Registered);
        Assert.Empty(older.Channel.Sent);
        Assert.Empty(resumed);
        Assert.Empty(said);
        if (why == "claimed") { StillTheKeepersClaim(older.Op!.Value); }
        Assert.Equal(why == "unresumable" ? 1 : 0, refreshLog.Count(l => l.Contains("cannot be refreshed (its launch settings were not kept)", StringComparison.Ordinal)));
    }

    // Mail set aside for good (held after its retries, or unsupported) is not waited for: it would hold a refresh back for ever.
    [Fact]
    public async Task Mail_held_for_good_does_not_hold_a_refresh_back()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var host = Updated();
        var refresh = Refresh(host);
        var older = await Older(Open(), host);
        var op = Mail(older.Session);
        var queued = Store()!.Outcome(op)!.Value;
        Assert.Null(Store()!.Transition(op, queued.Revision, queued.Receipt with { Reason = AgentBridge.Inbox.Host.InboxHost.Held + "no-effect-retries-exhausted: busy" }));
        at += refresh.Settle;
        await refresh.PassAsync(default);
        Assert.True(Store()!.Launch(older.Key)!.Suspended);
    }

    // A keeper that never goes idle (a turn that never ends, the Dec 18 fault) would otherwise run the old release for ever: past the
    // limit it is ended over its turn by the same suspend and resume, the turn's receipt left as its keeper left it, and a person is
    // told in plain words what was cut and that the session is back.
    [Fact]
    public async Task A_keeper_that_never_goes_idle_is_refreshed_over_its_turn_at_the_limit_and_what_was_cut_is_said()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var host = Updated();
        var refresh = Refresh(host);
        var older = await Older(Open(), host, "t7", claimed: true, held: 2);
        at += refresh.Limit - TimeSpan.FromSeconds(1);
        await refresh.PassAsync(default);
        Assert.True(Store()!.Launch(older.Key)!.Registered);

        at += TimeSpan.FromSeconds(1);
        await refresh.PassAsync(default);

        Assert.True(Store()!.Launch(older.Key)!.Suspended);
        Assert.Equal(["keeper.end"], older.Channel.Sent);
        StillTheKeepersClaim(older.Op!.Value);
        Assert.Contains(refreshLog, l => l.Contains("it has not gone idle in 30 min, so it is ended over its turn t7", StringComparison.Ordinal));
        gone.Add(Keeper.Pid);
        await refresh.PassAsync(default);

        Assert.Equal(older.Key, Assert.Single(resumed));
        Assert.Equal((true, older.Session), (Store()!.Launch(older.Key)!.Registered, Store()!.Launch(older.Key)!.Session));
        StillTheKeepersClaim(older.Op!.Value);
        var (session, what) = Assert.Single(said);
        Assert.Equal(older.Session, session);
        Assert.Equal($"it was restarted to run release {Ours}: its keeper ran {Earlier} and had not gone idle in 30 min. Its turn t7 was cut, and that turn's outcome is unknown"
            + "; the 2 message(s) held behind that turn go to the resumed session. The session was resumed and takes new messages", what);
        // Once per keeper: the session now runs under a keeper of this release, which is never a candidate again.
        at += refresh.Limit + refresh.Limit;
        await refresh.PassAsync(default);
        Assert.Single(resumed);
    }

    // A keeper is never ended by its pid for a refresh: a prompt it holds is journaled as submitting, so after a kill it would never be
    // delivered, and its runtime could outlive it beside the new keeper. One that does not end when asked is left running, a person is
    // told once, it is asked again with a growing wait, and the session is resumed only when that process has exited.
    [Fact]
    public async Task A_keeper_that_does_not_end_when_asked_is_never_killed_and_its_session_is_resumed_only_once_it_has_exited()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var host = Updated();
        var refresh = Refresh(host);
        var older = await Older(Open(), host, "t7", claimed: true, held: 2);
        at += refresh.Limit;
        await refresh.PassAsync(default);
        at += refresh.EndWait - TimeSpan.FromSeconds(1);
        await refresh.PassAsync(default);
        Assert.Equal(["keeper.end"], older.Channel.Sent);
        Assert.Empty(said);

        at += TimeSpan.FromSeconds(1);
        for (var i = 0; i < 3; i++) { await refresh.PassAsync(default); }
        Assert.Equal(["keeper.end", "keeper.end"], older.Channel.Sent);
        Assert.Contains("has not exited; it is left running and asked again (asked, next in 30 s)", Assert.Single(said).What, StringComparison.Ordinal);
        at += refresh.FirstRetry;
        await refresh.PassAsync(default);
        Assert.Equal(3, older.Channel.Sent.Count);
        Assert.Contains(refreshLog, l => l.Contains("next in 60 s", StringComparison.Ordinal));

        Assert.Empty(killed);
        Assert.Empty(resumed);
        Assert.Single(said);
        Assert.True(Store()!.Launch(older.Key)!.Suspended);

        gone.Add(Keeper.Pid);
        await refresh.PassAsync(default);
        Assert.Equal(older.Key, Assert.Single(resumed));
        Assert.True(Store()!.Launch(older.Key)!.Registered);
        Assert.Equal(2, said.Count);
        Assert.Empty(killed);
    }

    // A machine of many sessions never restarts them together: one refresh is finished before the next begins, and they are spaced.
    [Fact]
    public async Task Keepers_are_refreshed_one_at_a_time_and_spaced()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var host = Updated();
        var refresh = Refresh(host);
        var before = Open();
        var (first, second) = (await Older(before, host), await Older(before, host));
        at += refresh.Settle;

        await refresh.PassAsync(default);
        await refresh.PassAsync(default);
        Assert.Equal(1, new[] { first.Key, second.Key }.Count(k => Store()!.Launch(k)!.Suspended));

        gone.Add(Keeper.Pid);
        await refresh.PassAsync(default);
        var one = Assert.Single(resumed);
        var other = one == first.Key ? second.Key : first.Key;

        // The second waits out the spacing, though it is idle and its turn has come.
        at += refresh.Spacing - TimeSpan.FromSeconds(1);
        await refresh.PassAsync(default);
        Assert.True(Store()!.Launch(other)!.Registered);
        Assert.Single(resumed);

        at += TimeSpan.FromSeconds(1);
        await refresh.PassAsync(default);
        Assert.Equal([one, other], resumed);
        Assert.Equal((true, true), (Store()!.Launch(first.Key)!.Registered, Store()!.Launch(second.Key)!.Registered));
        Assert.Empty(host.OlderKeepers());
    }

    // A resume that does not come up is never remembered as given up: the row goes back to suspended with its settings, a person is
    // told once, it is tried again with a growing wait (never tightly), no other keeper is refreshed meanwhile, and its return is said.
    [Fact]
    public async Task A_refresh_whose_resume_fails_is_said_and_tried_again_with_backoff_and_never_given_up()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var host = Updated();
        var refresh = Refresh(host);
        var before = Open();
        var older = await Older(before, host);
        at += refresh.Settle;
        var waiting = await Older(before, host);
        gone.Add(Keeper.Pid);
        fails = "unloaded";

        await refresh.PassAsync(default);

        void StillSuspended()
        {
            Assert.True(Store()!.Launch(older.Key)!.Suspended);
            Assert.True(File.Exists(Path.Combine(root, "launches", older.Key.ToString("N") + ".json")));
            Assert.Empty(unresumedSaid);
            Assert.True(Store()!.Launch(waiting.Key)!.Registered);
        }
        StillSuspended();
        Assert.Equal($"its keeper was ended so it could run release {Ours}, and the session has not come back (its keeper ended without loading the session; try 1); it is tried again in 30 s, and its messages wait meanwhile", Assert.Single(said).What);

        // Not before its wait, however often it is looked at.
        at += refresh.FirstRetry - TimeSpan.FromSeconds(1);
        for (var i = 0; i < 5; i++) { await refresh.PassAsync(default); }
        Assert.Single(resumed);

        at += TimeSpan.FromSeconds(1);
        fails = "unregistered";
        await refresh.PassAsync(default);
        Assert.Equal(2, resumed.Count);
        StillSuspended();
        Assert.Single(said);
        Assert.Contains(refreshLog, l => l.StartsWith("[keeper-refresh-failed]", StringComparison.Ordinal) && l.Contains("try 2); it is tried again in 60 s", StringComparison.Ordinal));
        at += TimeSpan.FromSeconds(59);
        await refresh.PassAsync(default);
        Assert.Equal(2, resumed.Count);

        at += TimeSpan.FromSeconds(1);
        fails = null;
        await refresh.PassAsync(default);
        Assert.Equal(3, resumed.Count);
        Assert.Equal((true, older.Session), (Store()!.Launch(older.Key)!.Registered, Store()!.Launch(older.Key)!.Session));
        Assert.EndsWith("(after 2 failed tries)", said[1].What, StringComparison.Ordinal);
        Assert.True(Store()!.Launch(waiting.Key)!.Registered);

        // The wait never grows past its longest.
        Assert.Equal(TimeSpan.FromMinutes(10), refresh.LongestRetry);
    }

    // A launch resumed some other way while its refresh waited (from Launch, or by a host start) is left alone.
    [Fact]
    public async Task A_session_resumed_some_other_way_meanwhile_is_not_resumed_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var host = Updated();
        var refresh = Refresh(host);
        var older = await Older(Open(), host);
        at += refresh.Settle;
        await refresh.PassAsync(default);
        gone.Add(Keeper.Pid);
        Assert.Null(await Resume(host, older.Key, default));

        await refresh.PassAsync(default);
        Assert.Single(resumed);
        Assert.Contains(refreshLog, l => l.Contains("no longer waits for this refresh's resume", StringComparison.Ordinal));
    }

    // The one switch off: agents.headless.refreshKeepers, on unless stated false, read fresh.
    [Fact]
    public void Refreshing_keepers_is_on_unless_the_person_states_it_off()
    {
        static AgentPolicy Read(string json) => AgentPolicy.Read(JsonDocument.Parse(json).RootElement).Policy;
        Assert.True(AgentPolicy.Default.RefreshKeepers);
        Assert.True(AgentPolicy.Read(null).Policy.RefreshKeepers);
        Assert.True(Read("""{"headless":{"copilot":false}}""").RefreshKeepers);
        Assert.True(Read("""{"headless":{"refreshKeepers":true}}""").RefreshKeepers);
        Assert.False(Read("""{"headless":{"refreshKeepers":false}}""").RefreshKeepers);
        Assert.Contains(AgentPolicy.Read(JsonDocument.Parse("""{"headless":{"refreshKeepers":"no"}}""").RootElement).Problems, p => p.Contains("agents.headless.refreshKeepers", StringComparison.Ordinal));

        Directory.CreateDirectory(root);
        var output = new StringWriter();
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agents.headless.refreshKeepers", "false"], root, output, TextWriter.Null));
        Assert.Contains("It applies within seconds; no restart is needed.", output.ToString(), StringComparison.Ordinal);
        Assert.False(HostSettings.CurrentAgents(root).Policy.RefreshKeepers);
        Assert.Equal(0, ConfigCommands.Run(["config", "unset", "agents.headless.refreshKeepers"], root, TextWriter.Null, TextWriter.Null));
        Assert.True(HostSettings.CurrentAgents(root) is { Problem: null, Policy.RefreshKeepers: true });
    }
}
