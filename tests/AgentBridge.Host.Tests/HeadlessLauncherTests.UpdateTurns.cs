using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using Xunit;

// Owner, Dec 18: a machine whose headless sessions were always in a turn could not update all day: the host's stop was always refused.
public sealed partial class HeadlessLauncherTests
{
    // A named session whose keeper is connected; with a turn: an operation claimed for dispatch, and the keeper's report of it.
    async Task<(Guid Key, Guid Nonce, string Session, Guid? Op, KeeperChannelsTests.Chan Channel)> Connected(HeadlessLauncher headless, string? turn)
    {
        var (key, nonce, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel);
        if (turn is null) { return (key, nonce, session, null, channel); }
        var bytes = System.Text.Encoding.UTF8.GetBytes("work");
        var op = Guid.NewGuid();
        Assert.NotNull(Store()!.Admit(Envelope.Create(new(1, op, "acct", new(session, AddressMode.SuccessorAllowed, null), Guid.NewGuid(), 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes, DateTimeOffset.UtcNow, null, "c", null, null), new(OriginKind.Agent, "local", "peer"))).Receipt);
        var queued = Store()!.Outcome(op)!.Value;
        Assert.Null(Store()!.Transition(op, queued.Revision, queued.Receipt.Uncertain(InboxHost.Dispatching)));
        headless.Channels.Report(channel, JsonSerializer.SerializeToElement(new { request = key.ToString("D"), turn, since = DateTimeOffset.UtcNow.ToString("O"), held = 0, urgent = 0 }), DateTimeOffset.UtcNow);
        return (key, nonce, session, op, channel);
    }

    // The receipt of a turn in flight, exactly as its keeper left it: a claim, never processed, never settled from the host's side.
    void StillTheKeepersClaim(Guid op) =>
        Assert.Equal((ReceiptState.Queued, true, InboxHost.Dispatching), (Store()!.Outcome(op)!.Value.Receipt.State, Store()!.Outcome(op)!.Value.Receipt.Reconciling, Store()!.Outcome(op)!.Value.Receipt.Reason));

    // #9043, unattended (Chief, Dec 15; #9049): a turn refuses the stop, all or none; nothing is suspended or ended, the receipt untouched.
    [Fact]
    public async Task An_unattended_update_refuses_while_a_session_is_in_a_turn_and_touches_no_keeper()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var lines = new List<string>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Add) { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);

        var busy = await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync());

        Assert.Equal(1, busy.Busy);
        Assert.Empty(working.Channel.Sent);
        Assert.Empty(idle.Channel.Sent);
        Assert.Equal((true, true), (Store()!.Launch(working.Key)!.Registered, Store()!.Launch(idle.Key)!.Registered));
        Assert.Empty(headless.Suspended());
        StillTheKeepersClaim(working.Op!.Value);
        Assert.Contains(lines, l => l.StartsWith("not stopping for the update yet: headless session", StringComparison.Ordinal));
    }

    // Q2, #9043: an unattended bounded wait (AutoTurnWait) still refuses past its bound: TurnsBusyException, none ended; the idle hold is kept
    // for the retry (CarryHolds, #8864), which adopts it.
    [Fact]
    public async Task An_unattended_bounded_wait_refuses_past_its_bound_and_keeps_its_holds_for_the_retry()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);

        var busy = await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));

        Assert.Equal(1, busy.Busy);
        Assert.Empty(working.Channel.Sent);
        Assert.Empty(idle.Channel.Sent);
        Assert.Equal((true, true), (Store()!.Launch(working.Key)!.Registered, Store()!.Launch(idle.Key)!.Suspended));
        Assert.Empty(headless.Suspended());
        Assert.NotNull(await headless.SuspendForUpdateAsync(await headless.HoldTurnsAsync(TimeSpan.Zero, overTurns: true)));
        StillTheKeepersClaim(working.Op!.Value);
    }

    // #10714: a keeper an update holds runs on with its row suspended; its runtime stays its session's for discovery, so a held host's
    // discovery is not held on "unrecognised" copilot processes at every try.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_held_keepers_runtime_stays_its_sessions_for_discovery()
    {
        var at = DateTimeOffset.UtcNow;
        var runtime = new AgentBridge.Host.Core.Processes.AgentProcess(5001, at, "copilot --acp");
        var tree = new AgentBridge.Local.ProcessAncestry([new(5001, at, null), new(Keeper.Pid, Keeper.StartedAt, null)], true);
        var headless = Open(ancestry: id => id == 5001 ? tree : AgentBridge.Local.ProcessAncestry.Unknown);
        headless.InPackage = _ => true;
        var idle = await Connected(headless, null);
        Assert.Equal(idle.Session, headless.SessionsOf([runtime])[5001]);

        using (var hold = await headless.HoldTurnsAsync(TimeSpan.Zero))
        {
            Assert.True(Store()!.Launch(idle.Key)!.Suspended);
            Assert.Equal(idle.Session, headless.SessionsOf([runtime])[5001]);
        }
        Assert.True(Store()!.Launch(idle.Key)!.Registered);
        Assert.Equal(idle.Session, headless.SessionsOf([runtime])[5001]);
    }

    // #10374: mail queued for a session and not yet read.
    Guid Mail(string session)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("are you there?");
        var op = Guid.NewGuid();
        Assert.NotNull(Store()!.Admit(Envelope.Create(new(1, op, "acct", new(session, AddressMode.SuccessorAllowed, null), Guid.NewGuid(), 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes, DateTimeOffset.UtcNow, null, "c", null, null), new(OriginKind.Person, "local", null))).Receipt);
        return op;
    }
    void Read(Guid op) => Assert.Null(Store()!.Transition(op, Store()!.Outcome(op)!.Value.Revision, new Receipt(ReceiptState.Queued).Move(ReceiptState.Processed)));

    // #10374 (B, Eng R8): P0, sessions held deaf for hours while one other stayed in a turn: an unattended update's retries kept adopting
    // the same holds. One held MaxHeld is given back to read its mail, and no retry holds it again until that mail is read.
    [Fact]
    public async Task A_keeper_held_MaxHeld_is_given_back_and_not_held_again_until_its_mail_is_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        var headless = Open(clock: () => now);
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        var mail = Mail(idle.Session);
        now += HeadlessLauncher.MaxHeld - TimeSpan.FromSeconds(1);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);

        now += TimeSpan.FromSeconds(1);
        Assert.Equal(2, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(idle.Key)!.Registered);
        Assert.Equal(2, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(idle.Key)!.Registered);

        Read(mail);
        Assert.Equal(1, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);
        StillTheKeepersClaim(working.Op!.Value);
    }

    // #10714 (F2, Eng R8): a host could not update for hours: a session whose keeper said it was between turns kept receipts its runtime took
    // and never settled, so it counted as in a turn forever. Unmoved for StaleTurn with its keeper between turns, that is no turn: it is held
    // as an idle one is, its receipts left exactly as they are. One whose keeper has said nothing is still waited for.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_session_between_turns_with_only_stale_receipts_in_flight_does_not_hold_an_update()
    {
        var now = DateTimeOffset.UtcNow;
        var headless = Open(clock: () => now);
        headless.InPackage = _ => true;
        var (between, unheard) = (await Connected(headless, null), await Connected(headless, null));
        var (left, quiet) = (Turn(between.Session), Turn(unheard.Session));
        void Idle(bool ends) => headless.Channels.Report(between.Channel, ends
            ? JsonSerializer.SerializeToElement(AgentBridge.Inbox.Keeper.KeeperTurnReport.Payload(between.Key, null, ends: AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Ends))
            : JsonSerializer.SerializeToElement(new { request = between.Key.ToString("D"), held = 0, urgent = 0 }), now);
        Idle(ends: true);
        var before = (Store()!.Outcome(left)!.Value, Store()!.Outcome(quiet)!.Value);

        // Its work moved under StaleTurn ago: still a turn.
        Assert.Equal(2, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(between.Key)!.Registered);

        now = DateTimeOffset.UtcNow + HeadlessLauncher.StaleTurn;
        // T1 (Eng R8): only a keeper that checks for itself before it ends (ends: if-between on its current connection) is held over that work.
        Idle(ends: false);
        Assert.Equal(2, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Idle(ends: true);
        Assert.Equal(1, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.Equal((true, true), (Store()!.Launch(between.Key)!.Suspended, Store()!.Launch(unheard.Key)!.Registered));
        Assert.Equal(before, (Store()!.Outcome(left)!.Value, Store()!.Outcome(quiet)!.Value));
        Assert.Contains(logged, l => l.Contains(between.Session[..8], StringComparison.Ordinal) && l.Contains("between turns", StringComparison.Ordinal));
    }

    // #10714 (F3, owner, Dec 30): an unattended update refused for turns on every try for OverTurnsAfter goes over them, naming the session
    // that held it. Tries further apart than CarryHolds are a new run: a refusal long before counts for nothing.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task An_unattended_update_refused_for_turns_for_an_hour_goes_over_them_naming_the_session()
    {
        var now = DateTimeOffset.UtcNow - TimeSpan.FromHours(2);
        var headless = Open(clock: () => now);
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));

        now = DateTimeOffset.UtcNow;
        for (var tried = TimeSpan.Zero; tried < HeadlessLauncher.OverTurnsAfter; tried += TimeSpan.FromMinutes(5), now += TimeSpan.FromMinutes(5))
        {
            await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        }
        var over = await headless.HoldTurnsAsync(TimeSpan.Zero);

        Assert.NotNull(await headless.SuspendForUpdateAsync(over));
        Assert.True(Store()!.Launch(working.Key)!.Suspended);
        Assert.Contains(logged, l => l.StartsWith("stopping for the update over turns", StringComparison.Ordinal) && l.Contains(working.Session[..8], StringComparison.Ordinal));
    }

    // #10374 review: mail the dispatcher parks for good stays queued; the keeper it was given back for counts as reading only MaxHeld, so it
    // does not refuse every later unattended update.
    [Fact]
    public async Task A_keeper_given_back_stops_counting_as_reading_MaxHeld_later_even_if_its_mail_stays_queued()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        var headless = Open(clock: () => now);
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        Mail(idle.Session);
        now += HeadlessLauncher.MaxHeld;
        Assert.Equal(2, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);

        now += HeadlessLauncher.MaxHeld;
        Assert.Equal(1, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);
        StillTheKeepersClaim(working.Op!.Value);
    }

    // #10374 (A, Eng R8): a person's message to a session held between an unattended update's tries gives the hold back at once; the
    // next try does not hold it again while that message is unread. A session no update holds is left alone.
    [Fact]
    public async Task A_persons_message_wakes_a_session_held_between_an_updates_tries()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);
        headless.Wake(idle.Session);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);

        var mail = Mail(idle.Session);
        headless.Wake(idle.Session);
        Assert.True(Store()!.Launch(idle.Key)!.Registered);
        Assert.Equal(2, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(idle.Key)!.Registered);
        Read(mail);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);
        StillTheKeepersClaim(working.Op!.Value);
    }

    // A person's press (owner, Dec 18) never refuses for a turn: past its bound a keeper in a turn outside the installation is left running;
    // one inside it or unreadable is suspended and asked to end over its turn for the new host to resume. 7HWbt-/7HhjY8: so is an idle one; an
    // idle one outside it is given back, still registered, and never asked to end. 7HWbua: a press goes on when a suspended keeper's link
    // broke before it could be asked to end; it stays suspended, its keeper exits on its own, and the new host resumes it.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task A_persons_update_goes_on_past_its_bound_and_suspends_only_a_keeper_in_a_turn_inside_the_installation(bool inside, bool reached)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        headless.InPackage = _ => inside;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);
        if (!reached) { headless.Channels.Registered(working.Key, new KeeperChannelsTests.Chan { Fails = new IOException("pipe broken") }); }

        var held = await headless.HoldTurnsAsync(TimeSpan.Zero, overTurns: true);
        var suspension = await headless.SuspendForUpdateAsync(held);

        Assert.NotNull(suspension);
        Assert.True(suspension.Complete);
        Assert.Equal(inside ? [Keeper, Keeper] : [], suspension.Ended);
        Assert.Equal(inside ? ["keeper.end"] : Array.Empty<string>(), idle.Channel.Sent);
        Assert.Equal(inside && reached ? ["keeper.end"] : Array.Empty<string>(), working.Channel.Sent);
        Assert.Equal((inside, !inside), (Store()!.Launch(working.Key)!.Suspended, Store()!.Launch(working.Key)!.Registered));
        Assert.Equal((inside, !inside), (Store()!.Launch(idle.Key)!.Suspended, Store()!.Launch(idle.Key)!.Registered));
        StillTheKeepersClaim(working.Op!.Value);
    }

    // Eng, #9043: the keeper a person's press stops over its turn (it runs from the installation) is resumed by the new host after the restart.
    // Q2: so is one whose link is gone but whose keeper runs (the install ends it too), not asked to end; one exited (ended) is never resumed.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_keeper_a_persons_update_stopped_over_its_turn_is_resumed_by_the_next_host(bool goneRuns)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var old = Open(alive: _ => goneRuns);
        old.InPackage = _ => true;
        var (working, gone) = (await Connected(old, "t7"), await Connected(old, null));
        gone.Channel.Closing.SetResult();
        Assert.True((await old.SuspendForUpdateAsync(await old.HoldTurnsAsync(TimeSpan.Zero, overTurns: true)))!.Complete);
        Assert.Equal(["keeper.end"], working.Channel.Sent);
        Assert.Empty(gone.Channel.Sent);
        var next = Open();
        Assert.Equal((goneRuns ? new[] { working.Key, gone.Key } : [working.Key]).Order(), next.Suspended().Select(s => s.Key).Order());
        var kept = next.Suspended().Single(s => s.Key == working.Key);
        Assert.Equal((working.Key, working.Session), (kept.Key, kept.Session));
        var resuming = next.ResumeAsync(Start(working.Key), working.Session, CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Contains(working.Session, spawned[^1].Arguments);
        Assert.Null(await next.Registration()!.RegisterAsync(working.Key, nonce, Keeper));
        Assert.Null(next.Launch()!.CommitSession(working.Key, Keeper.Identity, working.Session));
        next.Committed(working.Key, working.Session);
        Assert.Null(await resuming);
        Assert.True(Store()!.Launch(working.Key)!.Registered);
        Assert.Equal(goneRuns ? [gone.Key] : Array.Empty<Guid>(), next.Suspended().Select(s => s.Key));
    }

    // #8396: what an update's stop kept of its keepers is replaced by each stop and kept only once the stop goes ahead: a refused stop
    // leaves no record claiming a restart, and a stop given back (the host keeps running) leaves nothing for a next host to say.
    [Fact]
    public async Task An_update_stop_keeps_each_keeper_and_its_turn_only_once_it_goes_ahead_and_one_given_back_keeps_none()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var path = Path.Combine(root, UpdateTurns.FileName);
        var headless = Open();
        headless.InPackage = _ => false;
        var (working, idle) = (await Connected(headless, "t7"), await Connected(headless, null));
        UpdateTurns.Write(root, account, [new(Guid.NewGuid(), "left-by-an-earlier-stop", "t1")], _ => { });
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync());
        Assert.False(File.Exists(path));

        Assert.True((await headless.SuspendForUpdateAsync(await headless.HoldTurnsAsync(TimeSpan.Zero, overTurns: true)))!.Complete);
        var record = JsonSerializer.Deserialize<UpdateTurns.Kept>(File.ReadAllText(path))!;
        Assert.Equal(account, record.Account);
        var kept = record.Turns;
        Assert.Equal(new[] { (working.Key, working.Session, (string?)"t7", Store()!.Launch(working.Key)!.Keeper), (idle.Key, idle.Session, null, Store()!.Launch(idle.Key)!.Keeper) }.OrderBy(t => t.Key),
            kept.Select(t => (t.Request, t.Session, t.Turn, t.Keeper)).OrderBy(t => t.Request));
        headless.UpdateAbandoned();
        Assert.False(File.Exists(path));
    }

    // #8396: the host after the update says once what became of each keeper the last one stopped over. A turn is said to go on only for
    // the same keeper process, and only as it reports over its new connection; a resumed session is said resumed, its turn not carried
    // over; a row still suspended not yet resumed; a failed resume failed; a keeper gone (in a turn or not) not running, to resume from Launch.
    [Fact]
    public async Task The_next_host_says_once_what_became_of_each_keeper_and_that_a_turn_went_on_only_for_the_same_keeper()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var before = Open();
        before.InPackage = _ => false;
        var (back, gone, other, paused) = (await Connected(before, "t7"), await Connected(before, "t9"), await Connected(before, "t3"), await Connected(before, "t5"));
        var (idleGone, idleBack) = (await Connected(before, null), await Connected(before, null));
        var (ended, quiet, failed) = (await Connected(before, "t2"), await Connected(before, "t4"), await Connected(before, "t6"));
        var (silent, loading) = (await Connected(before, "t8"), await Connected(before, "t1"));
        Assert.True((await before.SuspendForUpdateAsync(await before.HoldTurnsAsync(TimeSpan.Zero, overTurns: true)))!.Complete);
        var started = spawned.Count;
        // `other` is recorded as another process than the one that registers below, `silent` as one whose end cannot be proven; `paused`
        // was suspended for the update.
        UpdateTurns.Write(root, account, [.. UpdateTurns.Take(root, account, _ => { })!.Select(t => t.Request == other.Key ? t with { Keeper = "1:1" } : t.Request == silent.Key ? t with { Keeper = "77:1" } : t)], _ => { });
        Assert.Equal(paused.Key, Assert.Single(Store()!.SuspendAll([(paused.Key, Store()!.Launch(paused.Key)!.Keeper!)], overTurns: true).Suspended).Request);
        Assert.Single(Store()!.SuspendAll([(failed.Key, Store()!.Launch(failed.Key)!.Keeper!)], overTurns: true).Suspended);
        var fresh = Guid.NewGuid();
        Assert.True(Store()!.Resume(failed.Key, fresh) && Store()!.FailResume(failed.Key, fresh));
        // A loading row (registered at its resume nonce, its session not yet committed) is not yet resumed, though its keeper is connected.
        Assert.Single(Store()!.SuspendAll([(loading.Key, Store()!.Launch(loading.Key)!.Keeper!)], overTurns: true).Suspended);
        var resumedAt = Guid.NewGuid();
        Assert.True(Store()!.Resume(loading.Key, resumedAt));
        Assert.Null(Store()!.Register(loading.Key, resumedAt, "88:1"));

        var lines = new List<string>();
        var said = new List<(UpdateTurn Turn, KeeperFate Fate, string What)>();
        var after = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Add, exited: k => k.Pid == Keeper.Pid ? true : null)
        { KeeperCheck = TimeSpan.FromMilliseconds(10), CameBackWithin = TimeSpan.FromMilliseconds(200) });
        after.TurnsAcrossUpdate = said.AddRange;
        after.Channels.Registered(loading.Key, new KeeperChannelsTests.Chan());
        foreach (var again in new[] { back, other, idleBack, ended, quiet })
        {
            Assert.Null(await after.Registration()!.RegisterAsync(again.Key, again.Nonce, Keeper));
            Assert.Null(after.Launch()!.CommitSession(again.Key, Keeper.Identity, again.Session));
            var over = new KeeperChannelsTests.Chan();
            after.Channels.Registered(again.Key, over);
            if (again.Key == quiet.Key) { continue; }
            var turn = again.Key == back.Key ? "t7" : again.Key == other.Key ? "t3" : null;
            after.Channels.Report(over, JsonSerializer.SerializeToElement(new { request = again.Key.ToString("D"), turn, since = turn is null ? null : DateTimeOffset.UtcNow.ToString("O"), held = 0, urgent = 0 }), DateTimeOffset.UtcNow);
        }

        await after.ReportUpdateTurnsAsync(CancellationToken.None);

        Assert.Equal(new[] { (back.Session, KeeperFate.Same), (ended.Session, KeeperFate.Same), (quiet.Session, KeeperFate.Same), (gone.Session, KeeperFate.Gone), (other.Session, KeeperFate.Resumed),
            (paused.Session, KeeperFate.Resuming), (failed.Session, KeeperFate.Failed), (idleGone.Session, KeeperFate.Gone), (silent.Session, KeeperFate.Silent),
            (loading.Session, KeeperFate.Resuming) }.Order(), said.Select(t => (t.Turn.Session, t.Fate)).Order());
        string Line(string session, string turn) => Assert.Single(lines, l => l.StartsWith($"[keeper-update-turn] session {session[..8]} had turn {turn} running when the host restarted for the update: ", StringComparison.Ordinal));
        Assert.EndsWith(": its keeper is connected again; the turn that was running is still open", Line(back.Session, "t7"), StringComparison.Ordinal);
        Assert.EndsWith(": its keeper is connected again; the turn that was running has since ended", Line(ended.Session, "t2"), StringComparison.Ordinal);
        Assert.EndsWith(": its keeper is connected again; it has not yet reported whether the turn that was running is still open", Line(quiet.Session, "t4"), StringComparison.Ordinal);
        Assert.EndsWith(": the session was resumed under a new keeper; the turn that was running did not carry over, and its outcome is unknown", Line(other.Session, "t3"), StringComparison.Ordinal);
        Assert.EndsWith(": its session has not been resumed yet; the turn that was running did not carry over, and its outcome is unknown", Line(paused.Session, "t5"), StringComparison.Ordinal);
        Assert.EndsWith(": its session has not been resumed yet; the turn that was running did not carry over, and its outcome is unknown", Line(loading.Session, "t1"), StringComparison.Ordinal);
        Assert.EndsWith(": its keeper has not connected again in 0 s and may still be running; its turn's outcome is unknown", Line(silent.Session, "t8"), StringComparison.Ordinal);
        Assert.EndsWith(": its session could not be resumed; the turn's outcome is unknown", Line(failed.Session, "t6"), StringComparison.Ordinal);
        Assert.EndsWith("the session is not running, the turn's outcome is unknown; resume it from Launch", Line(gone.Session, "t9"), StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Contains($"session {idleGone.Session[..8]} had no turn running", StringComparison.Ordinal) && l.EndsWith("the session is not running; resume it from Launch", StringComparison.Ordinal));
        Assert.Equal(said.Single(t => t.Turn.Session == back.Session).What, Line(back.Session, "t7")[(Line(back.Session, "t7").IndexOf("update: ", StringComparison.Ordinal) + 8)..]);
        Assert.Equal(started, spawned.Count);
        StillTheKeepersClaim(back.Op!.Value);
        StillTheKeepersClaim(gone.Op!.Value);

        // What a keeper reported counts for the connection it reported over: on a new one, nothing is known until it reports again.
        Assert.True(after.Channels.Heard(back.Key));
        after.Channels.Registered(back.Key, new KeeperChannelsTests.Chan());
        Assert.False(after.Channels.Heard(back.Key));

        said.Clear();
        await after.ReportUpdateTurnsAsync(CancellationToken.None);
        Assert.Empty(said);
        Assert.False(File.Exists(Path.Combine(root, UpdateTurns.FileName)));
    }

    // #8396: one record that cannot be read, or is larger than this host would write, is no record (it only ever makes a notice) and is
    // not left to be tried again. What a record holds is said in a log and a notice, so only plain id characters of it are kept.
    [Fact]
    public void An_oversized_or_unreadable_record_says_nothing_and_what_a_record_holds_is_made_plain()
    {
        var path = Path.Combine(root, UpdateTurns.FileName);
        Directory.CreateDirectory(root);
        foreach (var bad in new[] { "{ not json", "[" + new string(' ', UpdateTurns.MaxBytes) + "]" })
        {
            File.WriteAllText(path, bad);
            Assert.Null(UpdateTurns.Take(root, account, _ => { }));
            Assert.False(File.Exists(path));
        }
        var id = Guid.NewGuid();
        File.WriteAllText(path, JsonSerializer.Serialize(new { Account = account, Turns = new object[] { new { Request = id, Session = "s-1\r\n[keeper-turn] forged", Turn = "t7\u001b[31m " + new string('x', 200) }, new { Request = id, Session = "\n", Turn = "t" } } }));
        var read = Assert.Single(UpdateTurns.Take(root, account, _ => { })!);
        Assert.Equal(("s-1keeper-turnforged", "t731m" + new string('x', 59)), (read.Session, read.Turn));
        Assert.False(File.Exists(path));
        // #8396 review: a record that cannot be read for an IO failure is deleted all the same, so no later host tries it again.
        if (!OperatingSystem.IsWindows()) { return; }
        File.WriteAllText(path, "[]");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete)) { Assert.Null(UpdateTurns.Take(root, account, _ => { })); }
        Assert.False(File.Exists(path));
    }

    // Review of #8396: the record is profile-wide, so the turns one account's host kept are said to no other account: not to one signed in
    // when the next host reads them, not when either account is unknown, and not when the account changes while the next host waits.
    [Fact]
    public async Task The_turns_kept_for_one_account_are_never_said_to_another_even_if_it_changes_during_the_wait()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var before = Open();
        var working = await Connected(before, "t7");
        var turn = new UpdateTurn(working.Key, working.Session, "t7", "1:1");
        var (lines, said, flip, ticks) = (new List<string>(), new List<(UpdateTurn Turn, KeeperFate Fate, string What)>(), false, 0);
        var after = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe", (_, _) => Keeper,
            clock: () => { if (flip && ++ticks == 2) { account = "other"; } return DateTimeOffset.UtcNow; }, log: lines.Add, exited: _ => null)
        { KeeperCheck = TimeSpan.FromMilliseconds(10), CameBackWithin = TimeSpan.FromMilliseconds(200) });
        after.TurnsAcrossUpdate = said.AddRange;

        foreach (var kept in new[] { "other", null })
        {
            UpdateTurns.Write(root, kept, [turn], _ => { });
            await after.ReportUpdateTurnsAsync(CancellationToken.None);
            Assert.Empty(said);
            Assert.False(File.Exists(Path.Combine(root, UpdateTurns.FileName)));
        }
        Assert.Equal(2, lines.Count(l => l == UpdateTurns.OtherAccount));
        Assert.DoesNotContain(lines, l => l.StartsWith("[keeper-update-turn]", StringComparison.Ordinal));

        UpdateTurns.Write(root, account, [turn], _ => { });
        flip = true;
        await after.ReportUpdateTurnsAsync(CancellationToken.None);
        Assert.Equal("other", account);
        Assert.Empty(said);
        Assert.Equal(3, lines.Count(l => l == UpdateTurns.OtherAccount));
        Assert.DoesNotContain(lines, l => l.StartsWith("[keeper-update-turn]", StringComparison.Ordinal));
        account = "acct";
    }

    // Review of #8396: a session resumed under another keeper that is not connected at the moment is not gone, even once the keeper the
    // record names has exited: it may still be running.
    [Fact]
    public async Task A_session_resumed_under_a_replacement_keeper_not_connected_is_said_silent_never_gone()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var before = Open();
        var working = await Connected(before, "t7");
        UpdateTurns.Write(root, account, [new(working.Key, working.Session, "t7", "1:1")], _ => { });
        var said = new List<(UpdateTurn Turn, KeeperFate Fate, string What)>();
        var after = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe", (_, _) => Keeper, exited: _ => true)
        { KeeperCheck = TimeSpan.FromMilliseconds(10), CameBackWithin = TimeSpan.FromMilliseconds(100) });
        after.TurnsAcrossUpdate = said.AddRange;

        await after.ReportUpdateTurnsAsync(CancellationToken.None);

        Assert.Equal(Keeper.Identity, Store()!.Launch(working.Key)!.Keeper);
        var (_, fate, what) = Assert.Single(said);
        Assert.Equal(KeeperFate.Silent, fate);
        Assert.DoesNotContain("resume it from Launch", what, StringComparison.Ordinal);
    }

    // Review of #8396: a session resumed from Launch during the wait moves to a new request; it is followed there, said resumed, never gone.
    [Fact]
    public async Task A_session_resumed_from_Launch_under_a_new_request_is_said_resumed_never_gone()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var working = await Connected(Open(), "t7");
        UpdateTurns.Write(root, account, [new(working.Key, working.Session, "t7", Keeper.Identity)], _ => { });
        Assert.Single(Store()!.SuspendAll([(working.Key, Store()!.Launch(working.Key)!.Keeper!)], overTurns: true).Suspended);
        var (moved, nonce, said) = (Guid.NewGuid(), Guid.NewGuid(), new List<(UpdateTurn Turn, KeeperFate Fate, string What)>());
        Assert.Null(Store()!.Adopt(moved, Guid.NewGuid(), working.Session, new AgentBridge.Inbox.Store.AdoptSource(working.Key, "* " + working.Session)));
        Assert.True(Store()!.Resume(moved, nonce));
        Assert.Null(Store()!.Register(moved, nonce, "88:1"));
        var after = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe", (_, _) => Keeper, exited: _ => true)
        { KeeperCheck = TimeSpan.FromMilliseconds(10), CameBackWithin = TimeSpan.FromMilliseconds(100) });
        Assert.Null(after.Launch()!.CommitSession(moved, "88:1", working.Session));
        after.TurnsAcrossUpdate = said.AddRange;
        after.Channels.Registered(moved, new KeeperChannelsTests.Chan());
        await after.ReportUpdateTurnsAsync(CancellationToken.None);
        Assert.Equal(KeeperFate.Resumed, Assert.Single(said).Fate);
    }

    // Review of #8396: what an update replaces is every payload of the installation (<root>\current and all of <root>\slots), not the rest
    // of <root>, where the runtime copy may sit. With no such layout, the host's own folder alone.
    [Theory]
    [InlineData(@"C:\apps\bridge\slots\0.1.2-a\agent-bridge-host.exe", @"C:\apps\bridge\slots\0.1.2-a", true)]   // the host's own slot
    [InlineData(@"C:\apps\bridge\slots\0.1.1-b\agent-bridge-host.exe", @"C:\apps\bridge\slots\0.1.2-a\", true)]  // an older slot
    [InlineData(@"C:\apps\bridge\current\agent-bridge-host.exe", @"C:\apps\bridge\slots\0.1.2-a", true)]         // current beside the slots
    [InlineData(@"C:\apps\bridge\slots\0.1.1-b\agent-bridge-host.exe", @"C:\apps\bridge\current", true)]         // a slot beside current
    [InlineData(@"C:\apps\bridge\session-console\1\agent-bridge-host.exe", @"C:\apps\bridge\current", false)]    // the runtime copy under the root
    [InlineData(@"C:\apps\bridge\currently\agent-bridge-host.exe", @"C:\apps\bridge\current", false)]            // a name that only begins the same
    [InlineData(@"C:\data\session-console\1\agent-bridge-host.exe", @"C:\apps\bridge\slots\0.1.2-a", false)]     // elsewhere
    [InlineData(@"C:\build\out\agent-bridge-host.exe", @"C:\build\out", true)]                                   // no installation layout: its own folder
    [InlineData(@"C:\build\other\agent-bridge-host.exe", @"C:\build\out", false)]
    [InlineData(@"C:\agent-bridge-host.exe", @"C:\", true)]                                                      // a filesystem root
    [InlineData(@"C:\tools\agent-bridge-host.exe", @"C:\", true)]
    public void A_keepers_program_is_in_the_installation_when_it_is_under_any_payload_an_update_replaces(string image, string hostFolder, bool replaceable) =>
        Assert.Equal(replaceable, KeeperImage.Replaceable(Local(image), Local(hostFolder)));

    // Program's top-level code cannot be called from a test, so this pins the order: which keepers are the installation's is known before the
    // host serves, so an update pressed at once never takes every keeper for the installation's and suspends one that runs elsewhere.
    [Fact]
    public void The_host_knows_which_keepers_are_the_installations_before_it_serves()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs")),
            @"(?m:^[ \t]*//.*$)", "");
        int Line(string statement) => Assert.Single(System.Text.RegularExpressions.Regex.Matches(program, @"(?m)^[ \t]*" + System.Text.RegularExpressions.Regex.Escape(statement))).Index;
        Assert.True(Line("headless.InPackage = ") < Line("startGate.Serving();"));
    }

    // The cases are written as Windows paths; elsewhere they are the same paths in that platform's form.
    static string Local(string path) => OperatingSystem.IsWindows() ? path : path.Replace("C:", "", StringComparison.Ordinal).Replace('\\', '/');
}
